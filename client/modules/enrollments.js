import {
    appState,
    getApiBase,
    getDemoPasswordForLogin,
    getSelectedStudentId,
    appendWebOpLog,
    appendWebCursorLog,
    refreshAll
} from './state.js';
import {
    WEB_ENROLLMENT_RETRY_POLICY,
    getWebAuthHeaders,
    generateWebIdempotencyKey,
    computeWebRetryDelayMs,
    isRetryableWebEnrollmentResponse,
    sleepMs
} from './http.js';
import { loginWebUser, updateWebSessionUi } from './auth.js';
import { isRegistrationBusy, registerWebEnrollmentToRoster } from './registrations.js';

export function parseWebEnrollmentDtoSafely(raw) {
    return {
        id: String(raw.id),
        student_id: String(raw.student_id),
        group_id: String(raw.group_id),
        discipline_id: String(raw.discipline_id),
        discipline_title: String(raw.discipline_title || ''),
        ects: Number(raw.ects),
        status: String(raw.status),
        version: Number(raw.version),
        created_at: String(raw.created_at),
        expires_at: String(raw.expires_at),
        created_at_local: String(raw.created_at_local || raw.created_at),
        university_tz: String(raw.university_tz || 'Europe/Kyiv'),
        instance_id: String(raw.instance_id || 'unknown')
    };
}

export async function loadWebDisciplines() {
    try {
        let cursor = null;
        const allDisciplines = [];
        const seenCursors = new Set();

        while (true) {
            const url = new URL(`${getApiBase()}/v1/disciplines`);
            url.searchParams.set('limit', '20');
            if (cursor) url.searchParams.set('after', cursor);

            const res = await fetch(url.toString(), { headers: getWebAuthHeaders() });
            if (!res.ok) throw new Error(`HTTP ${res.status}`);
            const data = await res.json();

            if (Array.isArray(data.items)) {
                allDisciplines.push(...data.items);
            }

            if (!data.next_cursor || seenCursors.has(data.next_cursor)) break;
            seenCursors.add(data.next_cursor);
            cursor = data.next_cursor;
        }

        const tbody = document.getElementById('webDisciplinesTableBody');
        tbody.innerHTML = '';

        for (const d of allDisciplines) {
            for (const g of (d.groups || [])) {
                const tr = document.createElement('tr');

                const tdId = document.createElement('td');
                const strongId = document.createElement('strong');
                strongId.textContent = g.id;
                tdId.appendChild(strongId);
                tr.appendChild(tdId);

                const tdTitle = document.createElement('td');
                tdTitle.textContent = (d.title || '') + ' ';
                const spanCode = document.createElement('span');
                spanCode.style.color = '#64748b';
                spanCode.textContent = `(${d.code || ''})`;
                tdTitle.appendChild(spanCode);
                tr.appendChild(tdTitle);

                const tdEcts = document.createElement('td');
                const strongEcts = document.createElement('strong');
                strongEcts.textContent = Number(d.ects || 0).toFixed(1);
                tdEcts.appendChild(strongEcts);
                tr.appendChild(tdEcts);

                const tdSeats = document.createElement('td');
                const strongAvail = document.createElement('strong');
                strongAvail.textContent = String(g.available);
                tdSeats.appendChild(strongAvail);
                tdSeats.appendChild(document.createTextNode(` / ${g.seats}`));
                tr.appendChild(tdSeats);

                const tdWindow = document.createElement('td');
                const divWin = document.createElement('div');
                divWin.style.fontSize = '11px';
                divWin.textContent = `${g.opens_at_local} \u2192 ${g.closes_at_local}`;
                const spanBadge = document.createElement('span');
                if (g.closed) {
                    spanBadge.className = 'badge badge-err';
                    spanBadge.textContent = 'Закрито';
                } else if (g.window_active) {
                    spanBadge.className = 'badge badge-ok';
                    spanBadge.textContent = 'Відкрито';
                } else {
                    spanBadge.className = 'badge badge-warn';
                    spanBadge.textContent = 'Поза вікном';
                }
                tdWindow.appendChild(divWin);
                tdWindow.appendChild(spanBadge);
                tr.appendChild(tdWindow);

                const tdActions = document.createElement('td');
                const btnEnroll = document.createElement('button');
                btnEnroll.className = 'teal';
                btnEnroll.style.padding = '4px 8px';
                btnEnroll.style.fontSize = '12px';
                btnEnroll.style.marginRight = '4px';
                btnEnroll.textContent = 'Записатися';
                btnEnroll.addEventListener('click', () => createWebEnrollment(g.id));
                tdActions.appendChild(btnEnroll);

                const btnClose = document.createElement('button');
                btnClose.className = 'secondary';
                btnClose.style.padding = '4px 8px';
                btnClose.style.fontSize = '12px';
                btnClose.textContent = 'Закрити';
                btnClose.addEventListener('click', () => closeWebGroup(g.id));
                tdActions.appendChild(btnClose);

                tr.appendChild(tdActions);
                tbody.appendChild(tr);
            }
        }
    } catch (err) {
        appendWebOpLog(`Помилка завантаження дисциплін: ${err.message}`);
    }
}

export async function createWebEnrollment(overrideGroupId = null, overrideStudentId = null, customOptions = {}) {
    if (overrideStudentId) {
        await loginWebUser(overrideStudentId, getDemoPasswordForLogin(overrideStudentId), {
            silent: true,
            skipRefresh: true
        });
    }

    const groupId = overrideGroupId !== null
        ? overrideGroupId
        : document.getElementById('webGroupIdSelect').value;

    const idempotencyKey = customOptions.idempotencyKey || generateWebIdempotencyKey();
    const secondChoiceVal = customOptions.secondChoiceGroupId !== undefined
        ? customOptions.secondChoiceGroupId
        : (document.getElementById('webSecondChoiceGroupSelect')?.value || '');
    const payload = secondChoiceVal
        ? { group_id: groupId, second_choice_group_id: secondChoiceVal }
        : { group_id: groupId };
    const serializedBody = JSON.stringify(payload);

    const policy = {
        ...WEB_ENROLLMENT_RETRY_POLICY,
        ...(customOptions.retryPolicy || {})
    };
    const fetchFn = customOptions.fetchImpl || fetch;
    const startedAtMs = Date.now();
    let attempt = 0;
    let lastUnknownReason = '';

    while (attempt < policy.maxAttempts) {
        const elapsedBeforeAttemptMs = Date.now() - startedAtMs;
        const remainingBudgetMs = policy.totalBudgetMs - elapsedBeforeAttemptMs;
        if (remainingBudgetMs <= 0) {
            appendWebOpLog(
                `Результат невідомий: загальний бюджет часу (${policy.totalBudgetMs} мс) вичерпано перед спробою ${attempt + 1}/${policy.maxAttempts}.\n` +
                `  Idempotency-Key: "${idempotencyKey}" (${lastUnknownReason || 'перевищено ліміт часу очікування'}).`
            );
            return { status: 0, body: null, headers: null, idempotencyKey, attempts: attempt, outcomeUnknown: true };
        }

        attempt++;
        const headers = getWebAuthHeaders(null, customOptions.tokenOverride);
        headers['Idempotency-Key'] = idempotencyKey;

        const controller = new AbortController();
        const perAttemptLimitMs = Number.isFinite(policy.attemptTimeoutMs) && policy.attemptTimeoutMs > 0
            ? policy.attemptTimeoutMs
            : policy.totalBudgetMs;
        const effectiveTimeoutMs = Math.max(1, Math.min(perAttemptLimitMs, remainingBudgetMs));
        let abortedByTimeout = false;
        const timeoutHandle = setTimeout(() => {
            abortedByTimeout = true;
            controller.abort(new Error(`Перевищено тайм-аут спроби (${effectiveTimeoutMs} мс)`));
        }, effectiveTimeoutMs);

        try {
            const res = await fetchFn(`${getApiBase()}/v1/enrollments`, {
                method: 'POST',
                headers,
                body: serializedBody,
                signal: controller.signal
            });

            const reqIdHeader = res.headers.get('X-Request-ID') || '—';
            const instanceHeader = res.headers.get('X-Instance-Id') || '—';
            const locationHeader = res.headers.get('Location') || '—';
            const retryAfterHeader = res.headers.get('Retry-After');

            let rawBody;
            try {
                rawBody = await res.json();
            } catch (bodyErr) {
                if (controller.signal.aborted || abortedByTimeout || (bodyErr && bodyErr.name === 'AbortError')) {
                    throw bodyErr;
                }
                if (res.status === 201) {
                    throw new Error(`Не вдалося повністю прочитати тіло відповіді 201 Created: ${bodyErr?.message || String(bodyErr)}`);
                }
                rawBody = {};
            }

            if (controller.signal.aborted || abortedByTimeout) {
                throw controller.signal.reason || new Error(`Перевищено тайм-аут спроби (${effectiveTimeoutMs} мс)`);
            }

            clearTimeout(timeoutHandle);

            if (res.status === 201) {
                if (!rawBody || typeof rawBody.id !== 'string' || !rawBody.id.trim()) {
                    throw new Error('Отримано статус 201 Created, але тіло відповіді не містить обов\'язкового підтвердження id запису');
                }
                const safeModel = parseWebEnrollmentDtoSafely(rawBody);
                appState.lastCreatedHeldEnrollmentId = safeModel.id;
                const btnReg = document.getElementById('btnRegisterWebEnrollmentToRoster');
                if (btnReg) {
                    btnReg.style.display = 'inline-block';
                    btnReg.textContent = `2. Зареєструвати запис у відомості (POST /registrations)`;
                }
                appendWebOpLog(
                    `[201 Created] Запис створено успішно (після COMMIT у PostgreSQL, спроба ${attempt}/${policy.maxAttempts}, Idempotency-Key="${idempotencyKey}")!\n` +
                    `  Location: ${locationHeader} | Вузол за Nginx: ${instanceHeader} | X-Request-ID: ${reqIdHeader}\n` +
                    `  id="${safeModel.id}", student_id="${safeModel.student_id}", group_id="${safeModel.group_id}", ` +
                    `ects=${safeModel.ects.toFixed(1)}, status="${safeModel.status}", created_at_local="${safeModel.created_at_local}"\n` +
                    `  (Перевірка О1.7: зайве поле сервера extra_server_field="${rawBody.extra_server_field}" безпечно проігноровано клієнтом).`
                );
                await refreshAll();
                return { status: res.status, body: rawBody, headers: res.headers, idempotencyKey, attempts: attempt };
            }

            if (isRetryableWebEnrollmentResponse(res.status, rawBody)) {
                lastUnknownReason = `HTTP ${res.status} (${rawBody.error_code || rawBody.title || 'тимчасова помилка'})`;
                const elapsedMs = Date.now() - startedAtMs;
                const delayMs = computeWebRetryDelayMs(attempt, retryAfterHeader, policy);

                if (attempt < policy.maxAttempts && (elapsedMs + delayMs) < policy.totalBudgetMs) {
                    appendWebOpLog(
                        `[Повтор О2.4 | Спроба ${attempt}/${policy.maxAttempts}] Отримано ${lastUnknownReason}. ` +
                        `Пауза ${delayMs} мс перед повтором із тим самим Idempotency-Key="${idempotencyKey}"...`
                    );
                    await sleepMs(delayMs);
                    continue;
                }

                appendWebOpLog(
                    `Результат невідомий: вичерпано ліміт повторних спроб (${attempt}/${policy.maxAttempts}) або бюджет часу (${policy.totalBudgetMs} мс) після ${lastUnknownReason}.\n` +
                    `  Idempotency-Key: "${idempotencyKey}" (хибне повідомлення про успіх заблоковано).`
                );
                await refreshAll();
                return { status: res.status, body: rawBody, headers: res.headers, idempotencyKey, attempts: attempt, outcomeUnknown: true };
            }

            appendWebOpLog(
                `[HTTP ${res.status} Problem Details] (${res.headers.get('Content-Type')})\n` +
                `  Вузол: ${instanceHeader} | X-Request-ID: ${reqIdHeader} | Спроб виконано: ${attempt} (постійна помилка не повторюється)\n` +
                `  type: ${rawBody.type}\n  title: ${rawBody.title}\n  status: ${rawBody.status}\n` +
                `  detail: ${rawBody.detail}\n  error_code: ${rawBody.error_code || '—'}`
            );
            await refreshAll();
            return { status: res.status, body: rawBody, headers: res.headers, idempotencyKey, attempts: attempt };
        } catch (err) {
            clearTimeout(timeoutHandle);
            const errMsg = abortedByTimeout
                ? `перевищено тайм-аут очікування відповіді (${effectiveTimeoutMs} мс, AbortController)`
                : (err?.message || String(err));
            lastUnknownReason = `мережевий збій / втрачена відповідь (${errMsg})`;
            const elapsedMs = Date.now() - startedAtMs;
            const delayMs = computeWebRetryDelayMs(attempt, null, policy);

            if (attempt < policy.maxAttempts && (elapsedMs + delayMs) < policy.totalBudgetMs) {
                appendWebOpLog(
                    `[Повтор О2.4 | Спроба ${attempt}/${policy.maxAttempts}] Мережева помилка або втрачена відповідь (${errMsg}). ` +
                    `Пауза ${delayMs} мс перед повтором із тим самим Idempotency-Key="${idempotencyKey}"...`
                );
                await sleepMs(delayMs);
                continue;
            }

            appendWebOpLog(
                `Результат невідомий: відповідь сервера не отримано після ${attempt} спроб у межах бюджету ${policy.totalBudgetMs} мс (${lastUnknownReason}).\n` +
                `  Idempotency-Key: "${idempotencyKey}" (операція могла бути зафіксована на сервері, але підтвердження не надійшло).`
            );
            return { status: 0, body: null, headers: null, idempotencyKey, attempts: attempt, outcomeUnknown: true };
        }
    }

    appendWebOpLog(
        `Результат невідомий: вичерпано бюджет повторних спроб для Idempotency-Key="${idempotencyKey}" (${lastUnknownReason}).`
    );
    return { status: 0, body: null, headers: null, idempotencyKey, attempts: attempt, outcomeUnknown: true };
}

export async function cancelWebEnrollment(enrollmentId) {
    if (isRegistrationBusy(enrollmentId)) {
        appendWebOpLog(`Неможливо змінити запис ${enrollmentId}: реєстрація у відомості ще виконується.`);
        return;
    }
    try {
        const res = await fetch(`${getApiBase()}/v1/enrollments/${enrollmentId}/cancel`, {
            method: 'POST',
            headers: getWebAuthHeaders(),
            body: JSON.stringify({ reason: 'Скасовано студентом через веб-клієнт' })
        });
        const body = await res.json().catch(() => ({}));
        if (res.ok) {
            appendWebOpLog(`[200 OK] Запис ${enrollmentId} скасовано (status="${body.status}", місце в групі ${body.group_id} повернуто).`);
            if (enrollmentId === appState.lastCreatedHeldEnrollmentId) {
                const btnReg = document.getElementById('btnRegisterWebEnrollmentToRoster');
                if (btnReg) btnReg.style.display = 'none';
                appState.lastCreatedHeldEnrollmentId = null;
            }
        } else {
            appendWebOpLog(`[HTTP ${res.status}] Помилка скасування: ${body.detail || body.title}`);
        }
        await refreshAll();
    } catch (err) {
        appendWebOpLog(`Помилка скасування запису: ${err.message}`);
    }
}

export async function confirmWebEnrollment(enrollmentId) {
    if (isRegistrationBusy(enrollmentId)) {
        appendWebOpLog(`Неможливо змінити запис ${enrollmentId}: реєстрація у відомості ще виконується.`);
        return;
    }
    try {
        const res = await fetch(`${getApiBase()}/v1/enrollments/${enrollmentId}/confirm`, {
            method: 'POST',
            headers: getWebAuthHeaders()
        });
        const body = await res.json().catch(() => ({}));
        if (res.ok) {
            appendWebOpLog(`[200 OK] Запис ${enrollmentId} успішно підтверджено (status="${body.status}").`);
            if (enrollmentId === appState.lastCreatedHeldEnrollmentId) {
                const btnReg = document.getElementById('btnRegisterWebEnrollmentToRoster');
                if (btnReg) btnReg.style.display = 'none';
                appState.lastCreatedHeldEnrollmentId = null;
            }
        } else {
            appendWebOpLog(`[HTTP ${res.status}] Помилка підтвердження: ${body.detail || body.title}`);
        }
        await refreshAll();
    } catch (err) {
        appendWebOpLog(`Помилка підтвердження запису: ${err.message}`);
    }
}

export async function patchWebEnrollmentGroup(enrollmentId, targetGroupId = null, version = null) {
    if (isRegistrationBusy(enrollmentId)) {
        appendWebOpLog(`Неможливо змінити запис ${enrollmentId}: реєстрація у відомості ще виконується.`);
        return;
    }
    const groupId = targetGroupId || document.getElementById('webPatchTargetGroupSelect')?.value || 'DISC-AI-02';
    const headers = getWebAuthHeaders();
    if (version !== null && version !== undefined) {
        headers['If-Match'] = `"${version}"`;
    }
    try {
        const res = await fetch(`${getApiBase()}/v1/enrollments/${enrollmentId}`, {
            method: 'PATCH',
            headers,
            body: JSON.stringify({ group_id: groupId })
        });
        const body = await res.json().catch(() => ({}));
        if (res.ok) {
            appendWebOpLog(`[200 OK | PATCH] Запис ${enrollmentId} переведено в групу ${body.group_id} (нова версія v${body.version}).`);
        } else {
            appendWebOpLog(`[HTTP ${res.status} | PATCH] Помилка зміни групи: ${body.detail || body.title}`);
        }
        await refreshAll();
    } catch (err) {
        appendWebOpLog(`Помилка PATCH запису: ${err.message}`);
    }
}

export async function closeWebGroup(groupId) {
    try {
        const res = await fetch(`${getApiBase()}/v1/groups/${groupId}/close`, {
            method: 'POST',
            headers: getWebAuthHeaders(),
            body: JSON.stringify({ reason: 'Закрито деканатом' })
        });
        const body = await res.json().catch(() => ({}));
        if (res.ok) {
            appendWebOpLog(`[200 OK] Групу ${groupId} закрито працівником деканату (closed=${body.closed}).`);
        } else {
            appendWebOpLog(`[HTTP ${res.status}] Відмова/помилка закриття групи: ${body.detail || body.title}`);
        }
        await refreshAll();
    } catch (err) {
        appendWebOpLog(`Помилка закриття групи: ${err.message}`);
    }
}

export async function readAllWebEnrollmentPages() {
    const limit = parseInt(document.getElementById('webCursorLimit').value, 10) || 2;
    const studentId = getSelectedStudentId();
    const tbody = document.getElementById('webEnrollmentsTableBody');
    tbody.innerHTML = '';

    if (!appState.webAccessToken) {
        appendWebCursorLog(`Потрібен вхід (POST /v1/auth/login) для читання GET /v1/enrollments.`);
        updateWebSessionUi();
        return;
    }

    let cursor = null;
    let pageNum = 0;
    const allItems = [];
    const seenCursors = new Set();
    let latestMeta = null;

    appendWebCursorLog(`Старт посторінкового обходу GET /v1/enrollments для ${studentId} з limit=${limit}...`);

    while (true) {
        pageNum++;
        const url = new URL(`${getApiBase()}/v1/enrollments`);
        url.searchParams.set('limit', String(limit));
        if (cursor) url.searchParams.set('after', cursor);

        const res = await fetch(url.toString(), { headers: getWebAuthHeaders() });
        const body = await res.json().catch(() => ({}));

        if (!res.ok) {
            appendWebCursorLog(`[Сторінка ${pageNum}] Помилка HTTP ${res.status}: ${body.detail || body.title}`);
            return;
        }

        latestMeta = body;
        const pageItems = (body.items || []).map(parseWebEnrollmentDtoSafely);
        allItems.push(...pageItems);

        appendWebCursorLog(
            `[Сторінка ${pageNum}] Отримано записів: ${pageItems.length} | ` +
            `next_cursor: ${body.next_cursor ? body.next_cursor.slice(0, 24) + '...' : 'null (кінець списку)'}`
        );

        if (!body.next_cursor) break;
        if (seenCursors.has(body.next_cursor)) {
            appendWebCursorLog(`[Увага] Виявлено повторний курсор (зациклення). Завершення обходу списку.`);
            break;
        }
        seenCursors.add(body.next_cursor);
        cursor = body.next_cursor;
    }

    if (latestMeta) {
        const badge = document.getElementById('webStudentStatusBadge');
        badge.textContent = `Студент: ${latestMeta.student_id} | Активних дисциплін: ${latestMeta.active_count}/${latestMeta.max_disciplines} | Кредитів ЄКТС: ${Number(latestMeta.active_ects).toFixed(1)}/${Number(latestMeta.max_ects).toFixed(1)}`;
    }

    for (const item of allItems) {
        const tr = document.createElement('tr');
        tr.dataset.enrollmentId = item.id;

        const tdId = document.createElement('td');
        tdId.style.fontFamily = 'monospace';
        tdId.style.fontSize = '11px';
        tdId.textContent = item.id;
        tr.appendChild(tdId);

        const tdGroup = document.createElement('td');
        const strongGroup = document.createElement('strong');
        strongGroup.textContent = item.group_id;
        const divTitle = document.createElement('div');
        divTitle.style.fontSize = '11px';
        divTitle.style.color = '#64748b';
        divTitle.textContent = item.discipline_title;
        tdGroup.appendChild(strongGroup);
        tdGroup.appendChild(divTitle);
        tr.appendChild(tdGroup);

        const tdEcts = document.createElement('td');
        tdEcts.textContent = item.ects.toFixed(1);
        tr.appendChild(tdEcts);

        const tdStatus = document.createElement('td');
        const spanStatus = document.createElement('span');
        spanStatus.className = (item.status === 'held' || item.status === 'confirmed') ? 'badge badge-ok' : 'badge badge-warn';
        spanStatus.textContent = `${item.status} (v${item.version})`;
        tdStatus.appendChild(spanStatus);
        tr.appendChild(tdStatus);

        const tdTime = document.createElement('td');
        tdTime.style.fontSize = '11px';
        tdTime.textContent = item.created_at_local;
        tr.appendChild(tdTime);

        const tdInst = document.createElement('td');
        const spanInst = document.createElement('span');
        spanInst.className = 'badge badge-ok';
        spanInst.textContent = item.instance_id;
        tdInst.appendChild(spanInst);
        tr.appendChild(tdInst);

        const hasPending = appState.pendingRegistrations.has(item.id);
        const isBusy = isRegistrationBusy(item.id);
        const tdActions = document.createElement('td');

        if (item.status === 'held' || hasPending) {
            const btnRoster = document.createElement('button');
            btnRoster.className = 'teal';
            btnRoster.style.padding = '3px 7px';
            btnRoster.style.fontSize = '11px';
            btnRoster.style.marginRight = '4px';
            btnRoster.dataset.action = 'registration-check';
            btnRoster.textContent = hasPending ? 'Перевірити' : 'У відомість';
            btnRoster.title = 'Зареєструвати у відомості деканату через чергу РПО (POST /registrations -> 202 Accepted)';
            btnRoster.disabled = appState.activeRegistrations.has(item.id);
            btnRoster.addEventListener('click', () => registerWebEnrollmentToRoster(item.id, btnRoster));
            tdActions.appendChild(btnRoster);
        }

        if (item.status === 'held') {
            const btnPatch = document.createElement('button');
            btnPatch.className = 'teal';
            btnPatch.style.padding = '3px 7px';
            btnPatch.style.fontSize = '11px';
            btnPatch.style.marginRight = '4px';
            btnPatch.dataset.action = 'patch';
            btnPatch.textContent = 'Змінити (PATCH)';
            btnPatch.title = 'Перевести запис в обрану групу (PATCH /v1/enrollments/{id})';
            btnPatch.disabled = isBusy;
            btnPatch.addEventListener('click', () => patchWebEnrollmentGroup(item.id, null, item.version));
            tdActions.appendChild(btnPatch);

            const btnConfirm = document.createElement('button');
            btnConfirm.className = 'secondary';
            btnConfirm.style.padding = '3px 7px';
            btnConfirm.style.fontSize = '11px';
            btnConfirm.style.marginRight = '4px';
            btnConfirm.dataset.action = 'confirm';
            btnConfirm.textContent = 'Підтвердити';
            btnConfirm.title = 'Підтвердити запис після фіксації у відомості деканату (POST /confirm)';
            btnConfirm.disabled = isBusy;
            btnConfirm.addEventListener('click', () => confirmWebEnrollment(item.id));
            tdActions.appendChild(btnConfirm);

            const btnCancel = document.createElement('button');
            btnCancel.className = 'danger';
            btnCancel.style.padding = '3px 7px';
            btnCancel.style.fontSize = '11px';
            btnCancel.dataset.action = 'cancel';
            btnCancel.textContent = 'Скасувати';
            btnCancel.disabled = isBusy;
            btnCancel.addEventListener('click', () => cancelWebEnrollment(item.id));
            tdActions.appendChild(btnCancel);
        }

        if (!tdActions.hasChildNodes()) tdActions.textContent = '—';
        tr.appendChild(tdActions);
        tbody.appendChild(tr);
    }

    appendWebCursorLog(`Обхід завершено: всього прочитано сторінок = ${pageNum}, всього записів = ${allItems.length}.`);
}

export async function testCorruptedCursor() {
    if (!appState.webAccessToken) {
        await loginWebUser('student-1', getDemoPasswordForLogin('student-1'), { silent: true, skipRefresh: true });
    }
    const res = await fetch(`${getApiBase()}/v1/enrollments?limit=2&after=corrupted_cursor_!@#`, {
        headers: getWebAuthHeaders()
    });
    const body = await res.json().catch(() => ({}));
    appendWebCursorLog(
        `Перевірка пошкодженого курсора -> HTTP ${res.status} (${res.headers.get('Content-Type')}): ` +
        `title="${body.title}", detail="${body.detail}", error_code="${body.error_code}"`
    );
}
