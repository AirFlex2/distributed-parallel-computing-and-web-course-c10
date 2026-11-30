// Клієнтський модуль взаємодії з API сервісу запису на дисципліни (Тема С10: Web + РПО, ЛР1)
// Написаний іншою мовою (JavaScript ES6+), ніж сервер (C# / ASP.NET Core 8.0) згідно з Д1.2 (Web).

function escapeHtml(str) {
    if (str === null || str === undefined) return '';
    return String(str)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#039;');
}

function getApiBase() {
    return document.getElementById('apiUrl').value.replace(/\/+$/, '');
}

const WEB_SESSION_TOKEN_KEY = 'c10_web_access_token';
let currentWebAccessToken = sessionStorage.getItem(WEB_SESSION_TOKEN_KEY) || '';
let currentWebUser = null;

function getDemoPasswordForLogin(login) {
    if (!login) return 'StudentPass2026!';
    const norm = String(login).trim().toLowerCase();
    return (norm === 'staff-1' || norm === 'deanery') ? 'StaffPass2026!' : 'StudentPass2026!';
}

function getSelectedStudentId() {
    if (currentWebUser && currentWebUser.student_id) {
        return currentWebUser.student_id;
    }
    const loginEl = document.getElementById('webLoginInput');
    return loginEl ? loginEl.value.trim() : 'student-1';
}

function setWebSession(token, user = null) {
    currentWebAccessToken = token || '';
    currentWebUser = user || null;
    if (currentWebAccessToken) {
        sessionStorage.setItem(WEB_SESSION_TOKEN_KEY, currentWebAccessToken);
    } else {
        sessionStorage.removeItem(WEB_SESSION_TOKEN_KEY);
    }
    updateWebSessionUi();
}

function updateWebSessionUi() {
    const sessionBadge = document.getElementById('webCurrentSessionBadge');
    const bannerBadge = document.getElementById('webStudentStatusBadge');
    if (currentWebUser && currentWebAccessToken) {
        if (sessionBadge) {
            sessionBadge.className = 'badge badge-ok';
            sessionBadge.textContent = `Увійшов: ${currentWebUser.username} (роль: ${currentWebUser.role}${currentWebUser.student_id ? ', студент: ' + currentWebUser.student_id : ''})`;
        }
        if (bannerBadge && currentWebUser.role === 'staff') {
            bannerBadge.textContent = `Персонал деканату: ${currentWebUser.username} (role: staff)`;
        }
    } else {
        if (sessionBadge) {
            sessionBadge.className = 'badge badge-warn';
            sessionBadge.textContent = 'Не авторизовано (увійдіть через POST /v1/auth/login)';
        }
        if (bannerBadge) {
            bannerBadge.textContent = 'Сесія Web не активна';
        }
    }
}

// Заголовки Web-користувача: ЛИШЕ непрозорий Bearer-токен Web-сесії (без X-User-Id та без службового токена РПО)
function getWebAuthHeaders(customRequestId = null, tokenOverride = undefined) {
    const token = tokenOverride !== undefined ? tokenOverride : currentWebAccessToken;
    const traceparent = document.getElementById('traceparentInput')?.value?.trim();
    const reqId = customRequestId || `web-req-${Date.now()}-${Math.floor(Math.random() * 10000)}`;
    const headers = {
        'Content-Type': 'application/json',
        'X-Request-ID': reqId
    };
    if (token) {
        headers['Authorization'] = `Bearer ${token}`;
    }
    if (traceparent) {
        headers['traceparent'] = traceparent;
    }
    return headers;
}

// Службові заголовки контуру РПО (окремо від Web-сесії користувача)
function getDpcAuthHeaders(customRequestId = null) {
    const token = document.getElementById('authToken').value.trim();
    const traceparent = document.getElementById('traceparentInput')?.value?.trim();
    const reqId = customRequestId || `dpc-req-${Date.now()}-${Math.floor(Math.random() * 10000)}`;
    const headers = {
        'Content-Type': 'application/json',
        'Authorization': `Bearer ${token}`,
        'X-Request-ID': reqId
    };
    if (traceparent) {
        headers['traceparent'] = traceparent;
    }
    return headers;
}

async function loginWebUser(loginOverride = null, passwordOverride = null, options = {}) {
    const login = (loginOverride ?? document.getElementById('webLoginInput')?.value ?? '').trim();
    const password = passwordOverride ?? (document.getElementById('webPasswordInput')?.value ?? '');

    if (document.getElementById('webLoginInput') && loginOverride !== null) {
        document.getElementById('webLoginInput').value = login;
    }
    if (document.getElementById('webPasswordInput') && passwordOverride !== null) {
        document.getElementById('webPasswordInput').value = password;
    }

    const res = await fetch(`${getApiBase()}/v1/auth/login`, {
        method: 'POST',
        headers: {
            'Content-Type': 'application/json',
            'X-Request-ID': `web-login-${Date.now()}`
        },
        body: JSON.stringify({ login, password })
    });

    const body = await res.json().catch(() => ({}));
    if (!res.ok) {
        if (!options.silent) {
            appendWebOpLog(`[HTTP ${res.status}] Помилка входу для '${login}': ${body.detail || body.title || 'Невірні дані'}`);
        }
        return { ok: false, status: res.status, body };
    }

    setWebSession(body.access_token, body.user);
    if (!options.silent) {
        appendWebOpLog(
            `[200 OK | POST /v1/auth/login] Вхід виконано: username="${body.user?.username}", role="${body.user?.role}", ` +
            `expires_at=${body.expires_at}, instance=${res.headers.get('X-Instance-Id') || '—'}.`
        );
    }
    if (!options.skipRefresh) {
        await refreshAll();
    }
    return { ok: true, status: res.status, body };
}

async function loadWebMe(customToken = undefined, options = {}) {
    const headers = getWebAuthHeaders(null, customToken);
    const res = await fetch(`${getApiBase()}/v1/me`, { headers });
    const body = await res.json().catch(() => ({}));

    if (!res.ok) {
        if (customToken === undefined && res.status === 401) {
            setWebSession('', null);
        }
        if (!options.silent) {
            appendWebOpLog(`[HTTP ${res.status} | GET /v1/me] Сесія недійсна: ${body.detail || body.title || 'Unauthorized'}`);
        }
        return { ok: false, status: res.status, body };
    }

    const profile = body.user ?? body;
    if (customToken === undefined) {
        setWebSession(currentWebAccessToken, profile);
    }
    if (!options.silent) {
        appendWebOpLog(
            `[200 OK | GET /v1/me] Поточний користувач: ${profile?.username} (role=${profile?.role}, ` +
            `student_id=${profile?.student_id || 'null'}), instance=${res.headers.get('X-Instance-Id') || '—'}.`
        );
    }
    return { ok: true, status: res.status, body };
}

async function logoutWebUser(options = {}) {
    if (!currentWebAccessToken) {
        if (!options.silent) {
            appendWebOpLog(`[Logout] Немає активного токена Web-сесії.`);
        }
        return { ok: false, status: 401 };
    }

    const revokedToken = currentWebAccessToken;
    const res = await fetch(`${getApiBase()}/v1/auth/logout`, {
        method: 'POST',
        headers: getWebAuthHeaders(null, revokedToken)
    });
    const body = await res.json().catch(() => ({}));
    setWebSession('', null);

    if (!options.silent) {
        appendWebOpLog(`[HTTP ${res.status} | POST /v1/auth/logout] Вихід виконано, серверний токен відкликано.`);
    }
    if (!options.skipRefresh) {
        await refreshAll();
    }
    return { ok: res.ok, status: res.status, revokedToken, body };
}

function appendLog(message) {
    const box = document.getElementById('experimentLog');
    const time = new Date().toLocaleTimeString('uk-UA', { hour12: false });
    box.textContent = `[${time}] ${message}\n` + box.textContent;
}

function appendWebOpLog(message) {
    const box = document.getElementById('webMainOpResult');
    const time = new Date().toLocaleTimeString('uk-UA', { hour12: false });
    box.textContent = `[${time}] ${message}\n` + box.textContent;
}

function appendWebCursorLog(message) {
    const box = document.getElementById('webCursorLog');
    const time = new Date().toLocaleTimeString('uk-UA', { hour12: false });
    box.textContent = `[${time}] ${message}\n` + box.textContent;
}

// ============================================================================
// ЧАСТИНА А: ФУНКЦІЇ КЛІЄНТА КУРСУ «ОБМІН ДАНИМИ У WEB-ЗАСТОСУНКАХ» (О1.7, Д1.2, Д1.5)
// ============================================================================

// Проєкція відомої моделі запису студента з ігноруванням невідомих зайвих полів сервера (О1.7)
function parseWebEnrollmentDtoSafely(raw) {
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

// Завантаження каталогу дисциплін та груп через балансувальник Nginx (GET /v1/disciplines) з повним обходом усіх сторінок (О1.5, О1.7)
async function loadWebDisciplines() {
    try {
        let cursor = null;
        const allDisciplines = [];
        const seenCursors = new Set();

        while (true) {
            const url = new URL(`${getApiBase()}/v1/disciplines`);
            url.searchParams.set('limit', '20');
            if (cursor) {
                url.searchParams.set('after', cursor);
            }

            const res = await fetch(url.toString(), {
                headers: getWebAuthHeaders()
            });
            if (!res.ok) throw new Error(`HTTP ${res.status}`);
            const data = await res.json();

            if (Array.isArray(data.items)) {
                allDisciplines.push(...data.items);
            }

            if (!data.next_cursor || seenCursors.has(data.next_cursor)) {
                break;
            }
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

// Web О2.4: Політика повторних спроб клієнта для POST /v1/enrollments
const WEB_ENROLLMENT_RETRY_POLICY = {
    maxAttempts: 4,          // 1 початкова спроба + до 3 повторів
    baseDelayMs: 200,        // початкова затримка експоненційного відступу
    maxDelayMs: 2500,        // верхня межа експоненційного відступу
    attemptTimeoutMs: 3500,  // ліміт часу очікування однієї спроби fetch через AbortController
    totalBudgetMs: 8000      // загальний гарантований бюджет часу на всю логічну операцію
};

function generateWebIdempotencyKey() {
    const rand = (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function')
        ? crypto.randomUUID()
        : `${Math.random().toString(36).slice(2)}-${Date.now()}`;
    return `idem-web-${Date.now()}-${rand}`;
}

function parseRetryAfterMs(retryAfterHeader, nowMs = Date.now()) {
    if (!retryAfterHeader) {
        return 0;
    }
    const trimmed = String(retryAfterHeader).trim();
    if (!trimmed) {
        return 0;
    }
    const seconds = Number(trimmed);
    if (Number.isFinite(seconds) && seconds >= 0) {
        return Math.ceil(seconds * 1000);
    }
    const parsedDateMs = Date.parse(trimmed);
    if (!Number.isNaN(parsedDateMs)) {
        return Math.max(0, parsedDateMs - nowMs);
    }
    return 0;
}

function computeWebRetryDelayMs(attemptNumber, retryAfterHeader = null, policy = WEB_ENROLLMENT_RETRY_POLICY) {
    const expDelay = Math.min(policy.maxDelayMs, policy.baseDelayMs * Math.pow(2, Math.max(0, attemptNumber - 1)));
    const jitter = Math.floor(Math.random() * policy.baseDelayMs);
    const computedBackoffWithJitter = expDelay + jitter;
    const retryAfterMs = parseRetryAfterMs(retryAfterHeader);
    // О2.4: Фактична пауза ніколи не менша за значення заголовка Retry-After
    return Math.max(computedBackoffWithJitter, retryAfterMs);
}

function isRetryableWebEnrollmentResponse(status, errorBody) {
    // 429 Too Many Requests та тимчасова недоступність 503 Service Unavailable (або 502/504 від шлюзу при аварії вузла О2.3)
    if (status === 429 || status === 503 || status === 502 || status === 504) {
        return true;
    }
    // 409 Conflict повторюється ТІЛЬКИ якщо ключ ідемпотентності ще обробляється (idempotency_key_in_progress).
    // Предметні конфлікти (group_full, duplicate_discipline_enrollment тощо) та постійні помилки (400, 401, 403, 404, 422) НЕ повторюються!
    if (status === 409) {
        const errorCode = errorBody && typeof errorBody.error_code === 'string'
            ? errorBody.error_code
            : '';
        return errorCode === 'idempotency_key_in_progress' || errorCode === 'concurrency_conflict';
    }
    return false;
}

function sleepMs(ms) {
    return new Promise(resolve => setTimeout(resolve, ms));
}

async function fetchWithIdempotentRetry(url, fetchOptions, maxRetries = 2) {
    let lastError = null;
    for (let attempt = 1; attempt <= maxRetries + 1; attempt++) {
        try {
            const res = await fetch(url, fetchOptions);
            if ((res.status === 429 || res.status === 502 || res.status === 503 || res.status === 504) && attempt <= maxRetries) {
                const delayMs = computeWebRetryDelayMs(attempt, res.headers.get('Retry-After'));
                await sleepMs(delayMs);
                continue;
            }
            return res;
        } catch (err) {
            lastError = err;
            if (attempt <= maxRetries) {
                const delayMs = computeWebRetryDelayMs(attempt, null);
                await sleepMs(delayMs);
                continue;
            }
        }
    }
    throw lastError || new Error('Network error during idempotent request');
}

// Головна операція (О1.4, О1.7, О2.2, О2.4): POST /v1/enrollments із Idempotency-Key,
// повторними спробами (exponential backoff + jitter + Retry-After) та захистом від хибного успіху («Результат невідомий»).
async function createWebEnrollment(overrideGroupId = null, overrideStudentId = null, customOptions = {}) {
    if (overrideStudentId) {
        await loginWebUser(overrideStudentId, getDemoPasswordForLogin(overrideStudentId), {
            silent: true,
            skipRefresh: true
        });
    }

    const groupId = overrideGroupId !== null
        ? overrideGroupId
        : document.getElementById('webGroupIdSelect').value;

    // Один логічний запит генерує один Idempotency-Key і зберігає те саме тіло у всіх повторних спробах
    const idempotencyKey = customOptions.idempotencyKey || generateWebIdempotencyKey();
    const payload = { group_id: groupId };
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

        // О2.4: Гарантоване обмеження часу виконання як окремої спроби, так і загального бюджету операції через AbortController.
        // Якщо запит буде перервано за тайм-аутом, наступна спроба (у межах залишку бюджету) використає ТОЙ САМИЙ Idempotency-Key і ТЕ САМЕ тіло.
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
                // Якщо під час читання тіла спрацював AbortController або обірвалося читання тіла 201 Created,
                // помилку не можна поглинати порожнім об'єктом — передаємо її у зовнішній catch для повтору з тим самим Idempotency-Key.
                if (controller.signal.aborted || abortedByTimeout || (bodyErr && bodyErr.name === 'AbortError')) {
                    throw bodyErr;
                }
                if (res.status === 201) {
                    throw new Error(`Не вдалося повністю прочитати тіло відповіді 201 Created: ${bodyErr && bodyErr.message ? bodyErr.message : String(bodyErr)}`);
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
                lastCreatedHeldEnrollmentId = safeModel.id;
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

                // Вичерпано спроби або бюджет часу на тимчасовій помилці (429 / 503 / 409 idempotency_key_in_progress)
                appendWebOpLog(
                    `Результат невідомий: вичерпано ліміт повторних спроб (${attempt}/${policy.maxAttempts}) або бюджет часу (${policy.totalBudgetMs} мс) після ${lastUnknownReason}.\n` +
                    `  Idempotency-Key: "${idempotencyKey}" (хибне повідомлення про успіх заблоковано).`
                );
                await refreshAll();
                return { status: res.status, body: rawBody, headers: res.headers, idempotencyKey, attempts: attempt, outcomeUnknown: true };
            }

            // Постійна помилка (400, 401, 403, 404, 422 або предметний 409 Conflict) — без повторних спроб!
            appendWebOpLog(
                `[HTTP ${res.status} Problem Details] (${res.headers.get('Content-Type')})\n` +
                `  Вузол: ${instanceHeader} | X-Request-ID: ${reqIdHeader} | Спроб виконано: ${attempt} (постійна помилка не повторюється)\n` +
                `  type: ${rawBody.type}\n` +
                `  title: ${rawBody.title}\n` +
                `  status: ${rawBody.status}\n` +
                `  detail: ${rawBody.detail}\n` +
                `  error_code: ${rawBody.error_code || '—'}`
            );
            await refreshAll();
            return { status: res.status, body: rawBody, headers: res.headers, idempotencyKey, attempts: attempt };
        } catch (err) {
            clearTimeout(timeoutHandle);
            const errMsg = abortedByTimeout
                ? `перевищено тайм-аут очікування відповіді (${effectiveTimeoutMs} мс, AbortController)`
                : (err && err.message ? err.message : String(err));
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

// Скасування запису студентом: POST /v1/enrollments/{id}/cancel
async function cancelWebEnrollment(enrollmentId) {
    if (isRegistrationBusy(enrollmentId)) {
        appendWebOpLog(
            `Неможливо змінити запис ${enrollmentId}: ` +
            `реєстрація у відомості ще виконується.`
        );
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
            if (enrollmentId === lastCreatedHeldEnrollmentId) {
                const btnReg = document.getElementById('btnRegisterWebEnrollmentToRoster');
                if (btnReg) btnReg.style.display = 'none';
                lastCreatedHeldEnrollmentId = null;
            }
        } else {
            appendWebOpLog(`[HTTP ${res.status}] Помилка скасування: ${body.detail || body.title}`);
        }
        await refreshAll();
    } catch (err) {
        appendWebOpLog(`Помилка скасування запису: ${err.message}`);
    }
}

let lastCreatedHeldEnrollmentId = null;
const activeRegistrations = new Set();
const pendingRegistrations = new Map();
const completedTerminalRegistrations = new Map();

function isRegistrationBusy(id) {
    return activeRegistrations.has(id) || pendingRegistrations.has(id);
}

function savePendingRegistrationsToStorage() {
    try {
        const obj = {};
        for (const [k, v] of pendingRegistrations.entries()) {
            obj[k] = v;
        }
        localStorage.setItem('c10_pending_registrations', JSON.stringify(obj));
    } catch { /* ignore storage errors */ }
}

function loadPendingRegistrationsFromStorage() {
    try {
        const raw = localStorage.getItem('c10_pending_registrations');
        if (!raw) return;
        const obj = JSON.parse(raw);
        for (const [k, v] of Object.entries(obj)) {
            if (v && (v.operationId || v.requestId)) {
                pendingRegistrations.set(k, v);
            }
        }
    } catch { /* ignore storage errors */ }
}

function updateWebAsyncOpBadge(status, labelText) {
    const badge = document.getElementById('webAsyncOpBadge');
    if (!badge) return;
    if (!status) {
        badge.style.display = 'none';
        return;
    }
    badge.style.display = 'inline-block';
    badge.textContent = labelText || `Операція: ${status}`;
    badge.className = 'badge ' + (
        status === 'succeeded' || status === 'done'
            ? 'badge-ok'
            : (status === 'failed' || status === 'rejected' ? 'badge-fail' : 'badge-warn')
    );
}

function parseRetryAfterSeconds(headerValue, fallbackSeconds = 1) {
    if (!headerValue) return fallbackSeconds;
    const parsed = parseFloat(headerValue);
    if (!isNaN(parsed) && parsed >= 0) {
        return Math.min(10, Math.max(0.5, parsed));
    }
    return fallbackSeconds;
}

function setEnrollmentRowButtonsDisabled(enrollmentId, disabled) {
    const rows = document.querySelectorAll(`tr[data-enrollment-id="${enrollmentId}"]`);
    rows.forEach(tr => {
        tr.querySelectorAll('button').forEach(btn => {
            btn.disabled = disabled;
        });
    });
}

// Наскрізна асинхронна реєстрація Web-запису у відомості деканату (Web ЛР4 О4.1–О4.5:
// POST /v1/enrollments/{id}/registrations -> 202 + Location + Retry-After -> опитування /v1/operations/{op})
async function registerWebEnrollmentToRoster(enrollmentId = null, triggerBtn = null) {
    const targetId = enrollmentId || lastCreatedHeldEnrollmentId;
    if (!targetId) {
        appendWebOpLog('Помилка: не вказано ідентифікатор Web-запису для реєстрації.');
        return;
    }

    if (activeRegistrations.has(targetId)) {
        appendWebOpLog(`Реєстрація для запису ${targetId} вже виконується. Зачекайте завершення.`);
        return;
    }

    if (completedTerminalRegistrations.has(targetId)) {
        const prev = completedTerminalRegistrations.get(targetId);
        appendWebOpLog(
            `[Увага] Операція для запису ${targetId} вже завершилася в термінальному стані '${prev.status}' (operationId=${prev.operationId || prev.requestId}).\n` +
            `Використовується постійний ключ '${prev.ik}', тому повторне надсилання не створює дублікат.`
        );
        return;
    }

    activeRegistrations.add(targetId);
    setEnrollmentRowButtonsDisabled(targetId, true);

    const btnReg = document.getElementById('btnRegisterWebEnrollmentToRoster');
    const isTargetTopBtn = (targetId === lastCreatedHeldEnrollmentId);

    if (triggerBtn) {
        triggerBtn.disabled = true;
    }
    if (btnReg && isTargetTopBtn) {
        btnReg.disabled = true;
    }

    try {
        let ik = `ik-reg-${targetId}`;
        let operationId = null;
        let pollUrl = null;
        let retryAfterSec = 1.5;
        let isLegacyQueue = false;

        if (pendingRegistrations.has(targetId)) {
            const pending = pendingRegistrations.get(targetId);
            operationId = pending.operationId || pending.requestId;
            ik = pending.ik || ik;
            pollUrl = pending.operationLocation || `/v1/operations/${operationId}`;
            retryAfterSec = pending.retryAfterSec || 1.5;
            isLegacyQueue = Boolean(pending.isLegacyQueue);
            updateWebAsyncOpBadge(pending.lastStatus || 'pending', `Операція ${String(operationId).slice(0, 8)}...: ${pending.lastStatus || 'pending'}`);
            appendWebOpLog(`[Відновлення/Повтор] Перевірка існуючої операції ${operationId} (${pollUrl}) для запису ${targetId}...`);
        } else {
            appendWebOpLog(`[1/3] Реєстрація Web-запису ${targetId} у відомості деканату (POST /v1/enrollments/${targetId}/registrations)...`);
            const postHeaders = getWebAuthHeaders();
            postHeaders['Idempotency-Key'] = ik;

            // Мережеві повтори при збоях використовують ТОЙ САМИЙ Idempotency-Key (О4.5)
            const res = await fetchWithIdempotentRetry(`${getApiBase()}/v1/enrollments/${targetId}/registrations`, {
                method: 'POST',
                headers: postHeaders,
                body: JSON.stringify({})
            }, 2);

            const rawBody = await res.json().catch(() => ({}));
            if (res.status !== 202) {
                appendWebOpLog(`[HTTP ${res.status}] Помилка запуску реєстрації: ${rawBody.detail || rawBody.title || 'Помилка'}`);
                await refreshAll();
                return;
            }

            operationId = rawBody.id;
            if (!operationId) {
                appendWebOpLog(`[HTTP 202 Accepted] Помилка: відповідь сервера не містить поля 'id'. Опитування неможливе.`);
                await refreshAll();
                return;
            }

            const locHeader = res.headers.get('Location');
            retryAfterSec = parseRetryAfterSeconds(res.headers.get('Retry-After'), 1.5);
            pollUrl = locHeader || `/v1/operations/${operationId}`;
            isLegacyQueue = pollUrl.includes('/enrollment-requests/');

            const initialState = rawBody.status || 'pending';
            pendingRegistrations.set(targetId, {
                operationId,
                requestId: operationId,
                operationLocation: pollUrl,
                retryAfterSec,
                lastStatus: initialState,
                isLegacyQueue,
                ik,
                timestamp: Date.now()
            });
            savePendingRegistrationsToStorage();

            updateWebAsyncOpBadge(initialState, `Операція ${operationId.slice(0, 8)}...: ${initialState}`);
            appendWebOpLog(
                `[2/3 202 Accepted] Операцію запущено: id=${operationId}, status="${initialState}", Location="${pollUrl}", Retry-After=${retryAfterSec}s.\n` +
                `  Виконується опитування стану з дотриманням Retry-After (Outbox -> Kafka -> worker -> external-sim)...`
            );
        }

        let isTerminal = false;
        let pollBody = null;
        let lastLoggedState = null;
        let transientErrorCount = 0;
        const startTime = Date.now();

        while (!isTerminal && (Date.now() - startTime < 45000)) {
            await new Promise(r => setTimeout(r, Math.max(400, Math.round(retryAfterSec * 1000))));

            let pollRes;
            try {
                pollRes = await fetch(`${getApiBase()}${pollUrl}`, {
                    headers: getWebAuthHeaders()
                });
            } catch (netErr) {
                transientErrorCount++;
                if (transientErrorCount > 5) {
                    appendWebOpLog(
                        `Помилка мережі при опитуванні ${pollUrl}: ${netErr.message}.\n` +
                        `Операція ${operationId} зберігається активною для повторної перевірки.`
                    );
                    savePendingRegistrationsToStorage();
                    await refreshAll();
                    return;
                }
                continue;
            }

            if (!pollRes.ok) {
                if (pollRes.status === 429 || pollRes.status === 502 || pollRes.status === 503 || pollRes.status === 504) {
                    transientErrorCount++;
                    if (transientErrorCount > 5) {
                        appendWebOpLog(
                            `Перевищено ліміт тимчасових помилок шлюзу (HTTP ${pollRes.status}). Операція ${operationId} зберігається активною.`
                        );
                        savePendingRegistrationsToStorage();
                        await refreshAll();
                        return;
                    }
                    retryAfterSec = parseRetryAfterSeconds(pollRes.headers.get('Retry-After'), Math.min(4, retryAfterSec * 1.5));
                    continue;
                }

                const errBody = await pollRes.json().catch(() => ({}));
                appendWebOpLog(
                    `Помилка опитування ${pollUrl} (HTTP ${pollRes.status}): ${errBody.detail || errBody.title || pollRes.statusText}.\n` +
                    `Операція ${operationId} залишається збереженою для безпеки.`
                );
                savePendingRegistrationsToStorage();
                await refreshAll();
                return;
            }

            transientErrorCount = 0;
            const currentRetry = pollRes.headers.get('Retry-After');
            if (currentRetry !== null) {
                retryAfterSec = parseRetryAfterSeconds(currentRetry, retryAfterSec);
            }

            const currentBody = await pollRes.json().catch(() => null);
            if (!currentBody) continue;

            pollBody = currentBody;
            const st = pollBody.status;
            updateWebAsyncOpBadge(st, `Операція ${String(operationId).slice(0, 8)}...: ${st} (v${pollBody.version || 1})`);

            if (st !== lastLoggedState) {
                lastLoggedState = st;
                appendWebOpLog(`  [Polling ${pollUrl}] status="${st}", version=${pollBody.version ?? '—'}, Retry-After=${currentRetry ?? '—'}`);
            }

            const pendingEntry = pendingRegistrations.get(targetId);
            if (pendingEntry) {
                pendingEntry.lastStatus = st;
                pendingEntry.retryAfterSec = retryAfterSec;
                savePendingRegistrationsToStorage();
            }

            if (st === 'succeeded' || st === 'failed' || st === 'done' || st === 'rejected') {
                isTerminal = true;
                break;
            }
        }

        if (!isTerminal) {
            appendWebOpLog(
                `Реєстрація для ${targetId} ще виконується (timeout 45 с). Операція ${operationId} зберігається для повторної перевірки.`
            );
            savePendingRegistrationsToStorage();
            await refreshAll();
            return;
        }

        const opSucceeded = (pollBody.status === 'succeeded' || (pollBody.status === 'done' && pollBody.recorded_in_roster === true));
        if (!opSucceeded) {
            const failureReason = pollBody.reason || pollBody.error || pollBody.result?.reason || 'Відмова зовнішньої системи деканату';
            pendingRegistrations.delete(targetId);
            savePendingRegistrationsToStorage();
            completedTerminalRegistrations.set(targetId, {
                status: pollBody.status,
                operationId,
                requestId: operationId,
                reason: failureReason,
                ik
            });

            updateWebAsyncOpBadge('failed', `Операція ${String(operationId).slice(0, 8)}...: failed (${failureReason})`);
            appendWebOpLog(
                `[3/3 Відмова] Операція ${operationId} завершилась у стані '${pollBody.status}' (v${pollBody.version || 1}). Причина: ${failureReason}.`
            );
            await refreshAll();
            return;
        }

        const webEnrRes = await fetch(`${getApiBase()}/v1/enrollments/${targetId}`, {
            headers: getWebAuthHeaders()
        });
        if (!webEnrRes.ok) {
            const errWeb = await webEnrRes.json().catch(() => ({}));
            appendWebOpLog(
                `Операцію ${operationId} виконано, але не вдалося перечитати запис (HTTP ${webEnrRes.status}): ${errWeb.detail || errWeb.title || 'Помилка'}.`
            );
            await refreshAll();
            return;
        }

        const webEnr = await webEnrRes.json();
        pendingRegistrations.delete(targetId);
        savePendingRegistrationsToStorage();

        completedTerminalRegistrations.set(targetId, {
            status: 'succeeded',
            operationId,
            requestId: operationId,
            effect_id: pollBody.result?.effect_id || null,
            ik
        });

        const effectLabel = pollBody.result?.effect_id ? `, effect_id=${pollBody.result.effect_id}` : '';
        updateWebAsyncOpBadge('succeeded', `Операція ${String(operationId).slice(0, 8)}...: succeeded${effectLabel}`);
        appendWebOpLog(
            `[3/3 Успіх] Операцію ${operationId} завершено (status="succeeded", v${pollBody.version || 2}${effectLabel})!\n` +
            `  Web-запис ${targetId} підтверджено у відомості: status="${webEnr.status}", version=${webEnr.version}.`
        );

        if (btnReg && isTargetTopBtn) {
            btnReg.style.display = 'none';
        }
        if (isTargetTopBtn) {
            lastCreatedHeldEnrollmentId = null;
        }

        await refreshAll();
    } catch (err) {
        appendWebOpLog(`Помилка реєстрації у відомості: ${err.message}`);
    } finally {
        activeRegistrations.delete(targetId);
        if (!isRegistrationBusy(targetId)) {
            setEnrollmentRowButtonsDisabled(targetId, false);
            if (triggerBtn) {
                triggerBtn.disabled = false;
            }
            if (btnReg && isTargetTopBtn) {
                btnReg.disabled = false;
            }
        } else {
            const rows = document.querySelectorAll(`tr[data-enrollment-id="${targetId}"]`);
            rows.forEach(tr => {
                tr.querySelectorAll('button').forEach(btn => {
                    btn.disabled = btn.dataset.action !== 'registration-check';
                    if (btn.dataset.action === 'registration-check') {
                        btn.textContent = 'Перевірити';
                    }
                });
            });
            if (btnReg && isTargetTopBtn) {
                btnReg.disabled = false;
                btnReg.textContent = `2. Перевірити стан реєстрації у відомості`;
            }
        }
    }
}

// Підтвердження запису після фіксації у відомості деканату (decanate_roster): POST /v1/enrollments/{id}/confirm
async function confirmWebEnrollment(enrollmentId) {
    if (isRegistrationBusy(enrollmentId)) {
        appendWebOpLog(
            `Неможливо змінити запис ${enrollmentId}: ` +
            `реєстрація у відомості ще виконується.`
        );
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
            if (enrollmentId === lastCreatedHeldEnrollmentId) {
                const btnReg = document.getElementById('btnRegisterWebEnrollmentToRoster');
                if (btnReg) btnReg.style.display = 'none';
                lastCreatedHeldEnrollmentId = null;
            }
        } else {
            appendWebOpLog(`[HTTP ${res.status}] Помилка підтвердження: ${body.detail || body.title}`);
        }
        await refreshAll();
    } catch (err) {
        appendWebOpLog(`Помилка підтвердження запису: ${err.message}`);
    }
}

// Зміна групи запису студентом (Web О3.2): PATCH /v1/enrollments/{id} із If-Match
async function patchWebEnrollmentGroup(enrollmentId, targetGroupId = null, version = null) {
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

// Закриття групи працівником деканату (лише role=staff): POST /v1/groups/{id}/close
async function closeWebGroup(groupId) {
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

// Посторінкове читання ВСІХ сторінок списку з курсором next_cursor до кінця (О1.5, О1.7)
async function readAllWebEnrollmentPages() {
    const limit = parseInt(document.getElementById('webCursorLimit').value, 10) || 2;
    const studentId = getSelectedStudentId();
    const tbody = document.getElementById('webEnrollmentsTableBody');
    tbody.innerHTML = '';

    if (!currentWebAccessToken) {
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
        if (cursor) {
            url.searchParams.set('after', cursor);
        }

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

        if (!body.next_cursor) {
            break;
        }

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

        const hasPending = pendingRegistrations.has(item.id);
        const isBusy = isRegistrationBusy(item.id);
        const tdActions = document.createElement('td');

        // Кнопка реєстрації/перевірки відображається для held АБО якщо є незавершена заявка в pendingRegistrations
        if (item.status === 'held' || hasPending) {
            const btnRoster = document.createElement('button');
            btnRoster.className = 'teal';
            btnRoster.style.padding = '3px 7px';
            btnRoster.style.fontSize = '11px';
            btnRoster.style.marginRight = '4px';
            btnRoster.dataset.action = 'registration-check';
            btnRoster.textContent = hasPending ? 'Перевірити' : 'У відомість';
            btnRoster.title = 'Зареєструвати у відомості деканату через чергу РПО (POST /registrations -> 202 Accepted)';
            btnRoster.disabled = activeRegistrations.has(item.id);
            btnRoster.addEventListener('click', () => registerWebEnrollmentToRoster(item.id, btnRoster));
            tdActions.appendChild(btnRoster);
        }

        // Кнопки прямого підтвердження та скасування створюються виключно для held.
        // Для підтвердженого запису (confirmed) з незавершеною перевіркою відображається лише кнопка «Перевірити».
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

        if (!tdActions.hasChildNodes()) {
            tdActions.textContent = '—';
        }
        tr.appendChild(tdActions);

        tbody.appendChild(tr);
    }

    appendWebCursorLog(`Обхід завершено: всього прочитано сторінок = ${pageNum}, всього записів = ${allItems.length}.`);
}

// Перевірка відхилення пошкодженого курсора з кодом 400 Bad Request у форматі Problem Details (О1.5)
async function testCorruptedCursor() {
    if (!currentWebAccessToken) {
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

// Автотест граничних правил Д1.1 та Д1.5:
// 1. Часове вікно [opens_at, closes_at): запит поза вікном -> 422 Unprocessable Content (enrollment_window_closed)
// 2. Ліміт ЄКТС: сума 30.0 -> 201 Created, сума 30.5 -> 422 Unprocessable Content (ects_limit_exceeded)
async function runWebBoundaryTests() {
    appendWebOpLog(`=== Старт автотесту граничних умов Д1.1 та Д1.5 ===`);
    appendWebOpLog(`1. Перевірка вікна запису: спроба запису в DISC-WINDOW-TEST поза вікном -> 422 Unprocessable Content...`);
    await createWebEnrollment('DISC-WINDOW-TEST', 'student-2');
    appendWebOpLog(`2. Перевірка ліміту ЄКТС: студент із 20.0 ЄКТС пробує 10.5 ЄКТС (20.0 + 10.5 = 30.5 > 30.0 -> 422 Unprocessable Content)...`);
    await createWebEnrollment('DISC-ECTS-10-5-G1', 'student-ects-20');
    appendWebOpLog(`3. Перевірка ліміту ЄКТС: студент із 20.0 ЄКТС записується на 10.0 ЄКТС (20.0 + 10.0 = 30.0 <= 30.0 -> 201 Created)...`);
    await createWebEnrollment('DISC-ECTS-10-G1', 'student-ects-20');
}

// Автотест кодів помилок Problem Details (401, 400, 422, 404, 409) без довіри до X-User-Id (Web ЛР1–ЛР3)
async function runWebProblemDetailsTests() {
    appendWebOpLog(`=== Старт автотесту Problem Details (401 / 400 / 422 / 404 / 409) ===`);

    // 1. 401 Unauthorized (без Bearer-токена Web-сесії)
    const anonHeaders = getWebAuthHeaders(null, '');
    const resNoAuth = await fetch(`${getApiBase()}/v1/enrollments`, {
        method: 'GET',
        headers: anonHeaders
    });
    const bNoAuth = await resNoAuth.json().catch(() => ({}));
    appendWebOpLog(`[Тест 401 без токена] Статус=${resNoAuth.status}, error_code="${bNoAuth.error_code}", detail="${bNoAuth.detail}"`);

    await loginWebUser('student-1', getDemoPasswordForLogin('student-1'), { silent: true, skipRefresh: true });

    // 2. 400 Bad Request (синтаксично некоректний JSON)
    const res400 = await fetch(`${getApiBase()}/v1/enrollments`, {
        method: 'POST',
        headers: getWebAuthHeaders(),
        body: '{"group_id": "DISC-WEB-01"'
    });
    const b400 = await res400.json().catch(() => ({}));
    appendWebOpLog(`[Тест 400 битий JSON] Статус=${res400.status}, title="${b400.title}", error_code="${b400.error_code}"`);

    // 3. 422 Unprocessable Entity (спроба передати student_id або status у тілі запиту — заборонено)
    const resOwnerBody = await fetch(`${getApiBase()}/v1/enrollments`, {
        method: 'POST',
        headers: getWebAuthHeaders(),
        body: JSON.stringify({ group_id: 'DISC-WEB-01', student_id: 'student-2' })
    });
    const bOwnerBody = await resOwnerBody.json().catch(() => ({}));
    appendWebOpLog(`[Тест 422 student_id у тілі] Статус=${resOwnerBody.status}, error_code="${bOwnerBody.error_code}"`);

    const resStatusBody = await fetch(`${getApiBase()}/v1/enrollments`, {
        method: 'POST',
        headers: getWebAuthHeaders(),
        body: JSON.stringify({ group_id: 'DISC-WEB-01', status: 'confirmed' })
    });
    const bStatusBody = await resStatusBody.json().catch(() => ({}));
    appendWebOpLog(`[Тест 422 status у тілі] Статус=${resStatusBody.status}, error_code="${bStatusBody.error_code}"`);

    // 4. 422 Unprocessable Entity (порожній group_id та перевищення ліміту K дисциплін у student-limit-max)
    await createWebEnrollment('   ');
    await createWebEnrollment('DISC-DB-01', 'student-limit-max');

    // 5. 404 Not Found (неіснуюча група)
    await createWebEnrollment('DISC-DOES-NOT-EXIST-999');

    // 6. 409 Conflict (вичерпання останнього місця в групі DISC-ONE-SEAT -> group_full)
    let tempHoldId = null;
    let s2Token = '';
    try {
        const loginS2 = await loginWebUser('student-2', getDemoPasswordForLogin('student-2'), { silent: true, skipRefresh: true });
        s2Token = loginS2.body?.access_token || '';
        if (s2Token) {
            const h2 = getWebAuthHeaders(null, s2Token);
            h2['Idempotency-Key'] = generateWebIdempotencyKey();
            const holdRes = await fetch(`${getApiBase()}/v1/enrollments`, {
                method: 'POST',
                headers: h2,
                body: JSON.stringify({ group_id: 'DISC-ONE-SEAT' })
            });
            if (holdRes.status === 201) {
                const holdBody = await holdRes.json().catch(() => ({}));
                tempHoldId = holdBody.id || null;
            }
        }
        await createWebEnrollment('DISC-ONE-SEAT', 'student-3');
    } finally {
        if (tempHoldId && s2Token) {
            await fetch(`${getApiBase()}/v1/enrollments/${tempHoldId}/cancel`, {
                method: 'POST',
                headers: getWebAuthHeaders(null, s2Token),
                body: JSON.stringify({ reason: 'Очищення після демонстрації 409 group_full' })
            }).catch(() => null);
        }
    }

    await loginWebUser('student-1', getDemoPasswordForLogin('student-1'), { silent: true });
}

// Web ЛР3 (О3.4): Повний 7-кроковий сценарій входу, доступу до власних/чужих об'єктів, ролі staff та виходу
let isWebLab3ScenarioRunning = false;

async function runWebLab3Scenario() {
    if (isWebLab3ScenarioRunning) {
        appendWebOpLog(`[Web ЛР3] Сценарій уже виконується, зачекайте завершення поточного прогону.`);
        return;
    }
    isWebLab3ScenarioRunning = true;
    appendWebOpLog(`=== Старт сценарію Web ЛР3 (О3.1–О3.4): Вхід, Доступ, Ролі та Вихід ===`);

    const prevUsername = currentWebUser?.username || 'student-1';
    const checks = [];
    const recordCheck = (step, ok, detail) => {
        checks.push({ step, ok: Boolean(ok), detail });
        if (!ok) {
            appendWebOpLog(`[ПОМИЛКА | ${step}] ${detail}`);
        }
    };

    let createdId = null;
    let student1Token = '';
    const sourceGroup = 'DISC-SEC-03';
    const targetGroupForPatch = 'DISC-DB-01';

    try {
        // Крок 1: Анонімний запит (та ігнорування підміни X-User-Id без токена) -> 401
        const resAnon = await fetch(`${getApiBase()}/v1/enrollments`, {
            method: 'GET',
            headers: { 'X-User-Id': 'student-1', 'X-Request-ID': `web-lr3-1-${Date.now()}` }
        });
        appendWebOpLog(`[О3.1 Крок 1] Анонімний GET /v1/enrollments (навіть із X-User-Id) -> HTTP ${resAnon.status} (очікується 401).`);
        recordCheck('Крок 1 (401 без токена)', resAnon.status === 401, `Очікувався HTTP 401, отримано ${resAnon.status}`);

        // Крок 2: Вхід студента student-1 -> токен і /v1/me
        const login1 = await loginWebUser('student-1', getDemoPasswordForLogin('student-1'), { silent: true, skipRefresh: true });
        student1Token = login1.body?.access_token || '';
        const me1 = await loadWebMe(student1Token, { silent: true });
        const me1Profile = me1.body?.user ?? me1.body;
        appendWebOpLog(`[О3.1 Крок 2] Вхід student-1 -> HTTP ${login1.status}, /v1/me HTTP ${me1.status}, role="${me1Profile?.role}".`);
        recordCheck(
            'Крок 2 (вхід student-1 і /v1/me)',
            login1.status === 200 && Boolean(student1Token) && me1.status === 200 && me1Profile?.role === 'user',
            `login=${login1.status}, me=${me1.status}, role=${me1Profile?.role}`
        );

        // Очищення попередніх незавершених held-бронювань student-1 у тестових групах сценарію перед початком Кроку 3
        if (student1Token) {
            const preListRes = await fetch(`${getApiBase()}/v1/enrollments?limit=50`, {
                headers: getWebAuthHeaders(null, student1Token)
            });
            if (preListRes.ok) {
                const preListBody = await preListRes.json().catch(() => ({}));
                for (const item of preListBody.items || []) {
                    if (item.status === 'held' && (item.group_id === sourceGroup || item.group_id === targetGroupForPatch)) {
                        await fetch(`${getApiBase()}/v1/enrollments/${item.id}/cancel`, {
                            method: 'POST',
                            headers: getWebAuthHeaders(null, student1Token),
                            body: JSON.stringify({ reason: 'Очищення перед повторним запуском сценарію Web ЛР3' })
                        });
                    }
                }
            }
        }

        // Крок 3: Створення запису + список своїх записів + PATCH зміни групи
        const createHeaders = getWebAuthHeaders(null, student1Token);
        createHeaders['Idempotency-Key'] = generateWebIdempotencyKey();
        const createRes = await fetch(`${getApiBase()}/v1/enrollments`, {
            method: 'POST',
            headers: createHeaders,
            body: JSON.stringify({ group_id: sourceGroup })
        });
        const createBody = await createRes.json().catch(() => ({}));
        createdId = createRes.status === 201 ? (createBody?.id || null) : null;

        let listStatus = 0;
        let listContainsCreated = false;
        let patchStatus = 0;
        if (createdId) {
            const listRes = await fetch(`${getApiBase()}/v1/enrollments?limit=50`, {
                headers: getWebAuthHeaders(null, student1Token)
            });
            listStatus = listRes.status;
            const listBody = await listRes.json().catch(() => ({}));
            listContainsCreated = Array.isArray(listBody.items) && listBody.items.some((x) => x.id === createdId);

            const patchHeaders = getWebAuthHeaders(null, student1Token);
            const etag = createRes.headers?.get('ETag');
            if (etag) patchHeaders['If-Match'] = etag;
            const patchRes = await fetch(`${getApiBase()}/v1/enrollments/${createdId}`, {
                method: 'PATCH',
                headers: patchHeaders,
                body: JSON.stringify({ group_id: targetGroupForPatch })
            });
            patchStatus = patchRes.status;
            appendWebOpLog(
                `[О3.2 Крок 3] Створено ${createdId} (HTTP ${createRes.status}), список GET=${listStatus} (наявний=${listContainsCreated}) та виконано PATCH -> ${targetGroupForPatch} (HTTP ${patchStatus}).`
            );
        } else {
            appendWebOpLog(
                `[О3.2 Крок 3] Помилка створення запису: HTTP ${createRes.status} (${createBody?.error_code || createBody?.detail || 'unknown'}).`
            );
        }
        recordCheck(
            'Крок 3 (POST 201 + GET список + PATCH 200)',
            createRes.status === 201 && Boolean(createdId) && listStatus === 200 && listContainsCreated && patchStatus === 200,
            `create=${createRes.status}, list=${listStatus}, contains=${listContainsCreated}, patch=${patchStatus}`
        );

        // Крок 4: Спроба студента закрити групу (staff-only) -> 403 Forbidden
        const resStudentClose = await fetch(`${getApiBase()}/v1/groups/DISC-WEB-01/close`, {
            method: 'POST',
            headers: getWebAuthHeaders(null, student1Token),
            body: JSON.stringify({ reason: 'Спроба студента' })
        });
        appendWebOpLog(`[О3.2 Крок 4] Спроба student-1 (role=user) викликати POST /v1/groups/.../close -> HTTP ${resStudentClose.status} (очікується 403).`);
        recordCheck('Крок 4 (403 для role=user на /close)', resStudentClose.status === 403, `Очікувався HTTP 403, отримано ${resStudentClose.status}`);

        // Крок 5: Вхід як student-2 -> перевірка відсутності чужого запису у списку та однакового 404 на чужий і неіснуючий ID
        const login2 = await loginWebUser('student-2', getDemoPasswordForLogin('student-2'), { silent: true, skipRefresh: true });
        const student2Token = login2.body?.access_token || '';
        const list2Res = await fetch(`${getApiBase()}/v1/enrollments?limit=50`, {
            headers: getWebAuthHeaders(null, student2Token)
        });
        const list2Body = await list2Res.json().catch(() => ({}));
        const foreignVisibleInList = createdId && Array.isArray(list2Body.items)
            ? list2Body.items.some((x) => x.id === createdId)
            : false;

        let foreignStatus = 0;
        if (createdId) {
            const resForeign = await fetch(`${getApiBase()}/v1/enrollments/${createdId}`, {
                headers: getWebAuthHeaders(null, student2Token)
            });
            foreignStatus = resForeign.status;
        }
        const resMissing = await fetch(`${getApiBase()}/v1/enrollments/00000000-0000-0000-0000-000000000999`, {
            headers: getWebAuthHeaders(null, student2Token)
        });
        appendWebOpLog(
            `[О3.2 Крок 5] student-2: список HTTP ${list2Res.status} (чужий видимий=${foreignVisibleInList}), чужий запис: HTTP ${foreignStatus} vs неіснуючий: HTTP ${resMissing.status}.`
        );
        recordCheck(
            'Крок 5 (404-паритет та ізоляція списку student-2)',
            login2.status === 200 && Boolean(createdId) && list2Res.status === 200 && !foreignVisibleInList && foreignStatus === 404 && resMissing.status === 404,
            `login2=${login2.status}, list2=${list2Res.status}, visible=${foreignVisibleInList}, foreign=${foreignStatus}, missing=${resMissing.status}`
        );

        // Крок 6: Вхід персоналу staff-1 (role=staff) -> перевірка /v1/me
        const loginStaff = await loginWebUser('staff-1', getDemoPasswordForLogin('staff-1'), { silent: true, skipRefresh: true });
        const staffToken = loginStaff.body?.access_token || '';
        const meStaff = await loadWebMe(staffToken, { silent: true });
        const staffRole = (meStaff.body?.user ?? meStaff.body)?.role;
        appendWebOpLog(`[О3.1/О3.2 Крок 6] Вхід staff-1 -> HTTP ${loginStaff.status}, /v1/me HTTP ${meStaff.status}, role="${staffRole}".`);
        recordCheck(
            'Крок 6 (вхід staff-1 і role=staff)',
            loginStaff.status === 200 && Boolean(staffToken) && meStaff.status === 200 && staffRole === 'staff',
            `loginStaff=${loginStaff.status}, meStaff=${meStaff.status}, role=${staffRole}`
        );

        // Крок 7: Logout та перевірка, що відкликаний токен більше не приймається (401)
        const logoutRes = await logoutWebUser({ silent: true, skipRefresh: true });
        const resAfterLogout = await fetch(`${getApiBase()}/v1/me`, {
            headers: getWebAuthHeaders(null, staffToken)
        });
        appendWebOpLog(`[О3.1 Крок 7] Logout HTTP ${logoutRes.status}, GET /v1/me з відкликаним після Logout токеном -> HTTP ${resAfterLogout.status} (очікується 401).`);
        recordCheck(
            'Крок 7 (logout і 401 після відкликання)',
            logoutRes.ok && resAfterLogout.status === 401,
            `logout=${logoutRes.status}, afterLogout=${resAfterLogout.status}`
        );
    } catch (err) {
        recordCheck('Виняток під час сценарію', false, err?.message || String(err));
    } finally {
        if (createdId) {
            try {
                const cleanupLogin = await loginWebUser('student-1', getDemoPasswordForLogin('student-1'), { silent: true, skipRefresh: true });
                const cleanupToken = cleanupLogin.body?.access_token;
                if (cleanupToken) {
                    const cancelRes = await fetch(`${getApiBase()}/v1/enrollments/${createdId}/cancel`, {
                        method: 'POST',
                        headers: getWebAuthHeaders(null, cleanupToken),
                        body: JSON.stringify({ reason: 'Автоочищення після завершення сценарію Web ЛР3' })
                    });
                    appendWebOpLog(`[Очищення] Скасовано тестовий запис ${createdId} -> HTTP ${cancelRes.status}.`);
                }
            } catch (cleanupErr) {
                appendWebOpLog(`[Попередження очищення] Не вдалося скасувати ${createdId}: ${cleanupErr?.message || String(cleanupErr)}`);
            }
        }

        // Повертаємо сесію початкового користувача (або student-1) для зручності подальшої роботи в інтерфейсі
        const restoreUser = ['student-1', 'student-2', 'student-3', 'staff-1', 'deanery'].includes(prevUsername)
            ? prevUsername
            : 'student-1';
        try {
            await loginWebUser(restoreUser, getDemoPasswordForLogin(restoreUser), { silent: true });
        } catch (restoreErr) {
            appendWebOpLog(`[Попередження сесії] Не вдалося відновити сесію ${restoreUser}: ${restoreErr?.message || String(restoreErr)}`);
        }

        const failedChecks = checks.filter((c) => !c.ok);
        const totalExpectedChecks = 7;
        if (failedChecks.length === 0 && checks.length === totalExpectedChecks) {
            appendWebOpLog(`=== Сценарій Web ЛР3 УСПІШНО ЗАВЕРШЕНО (${checks.length}/${totalExpectedChecks} перевірок пройдено), відновлено сесію ${restoreUser} ===`);
        } else {
            const summary = failedChecks.map((c) => `${c.step}: ${c.detail}`).join('; ') || `виконано лише ${checks.length}/${totalExpectedChecks} перевірок`;
            appendWebOpLog(`=== Сценарій Web ЛР3 ЗАВЕРШЕНО З ПОМИЛКАМИ (${checks.length - failedChecks.length}/${totalExpectedChecks} пройдено): ${summary} ===`);
        }
        isWebLab3ScenarioRunning = false;
    }
}

// Web ЛР4 (О4.1–О4.5): Відтворюваний сценарій асинхронної операції (202 + Location + Retry-After -> Polling -> CORS)
let isWebLab4ScenarioRunning = false;

async function runWebLab4Scenario() {
    if (isWebLab4ScenarioRunning) {
        appendWebOpLog('[Web ЛР4] Сценарій уже виконується, зачекайте завершення.');
        return;
    }
    isWebLab4ScenarioRunning = true;
    appendWebOpLog('=== Старт сценарію Web ЛР4 (О4.1–О4.5): Async Operation + Location + Retry-After + Polling ===');

    const prevUsername = currentWebUser?.username || 'student-1';
    const testUser = 'student-web-o21-500';
    const testGroup = 'DISC-SEC-03';
    const checks = [];
    const recordCheck = (step, ok, detail) => {
        checks.push({ step, ok: Boolean(ok), detail });
        if (!ok) {
            appendWebOpLog(`[ПОМИЛКА | ${step}] ${detail}`);
        }
    };

    let createdEnrollmentId = null;
    let operationId = null;
    let terminalStatus = null;
    let testToken = '';

    try {
        const loginRes = await loginWebUser(testUser, getDemoPasswordForLogin(testUser), { silent: true, skipRefresh: true });
        testToken = loginRes.body?.access_token || '';
        recordCheck('Крок 1 (вхід тестового студента)', loginRes.status === 200 && Boolean(testToken), `status=${loginRes.status}`);

        // Очищення можливих попередніх held-записів виділеного тестового студента в групі сценарію
        if (testToken) {
            const listRes = await fetch(`${getApiBase()}/v1/enrollments?limit=50`, {
                headers: getWebAuthHeaders(null, testToken)
            });
            if (listRes.ok) {
                const listBody = await listRes.json().catch(() => ({}));
                for (const item of listBody.items || []) {
                    if (item.status === 'held' && item.group_id === testGroup) {
                        await fetch(`${getApiBase()}/v1/enrollments/${item.id}/cancel`, {
                            method: 'POST',
                            headers: getWebAuthHeaders(null, testToken)
                        }).catch(() => null);
                    }
                }
            }
        }

        // Якщо студент уже мав confirmed на testGroup — перемикаємося на резервну групу DISC-DB-01
        let activeGroup = testGroup;
        const cHeaders1 = getWebAuthHeaders(null, testToken);
        cHeaders1['Idempotency-Key'] = generateWebIdempotencyKey();
        let createRes = await fetch(`${getApiBase()}/v1/enrollments`, {
            method: 'POST',
            headers: cHeaders1,
            body: JSON.stringify({ group_id: activeGroup })
        });
        if (createRes.status === 409) {
            activeGroup = 'DISC-DB-01';
            const cHeaders2 = getWebAuthHeaders(null, testToken);
            cHeaders2['Idempotency-Key'] = generateWebIdempotencyKey();
            createRes = await fetch(`${getApiBase()}/v1/enrollments`, {
                method: 'POST',
                headers: cHeaders2,
                body: JSON.stringify({ group_id: activeGroup })
            });
        }
        const createBody = await createRes.json().catch(() => ({}));
        createdEnrollmentId = createRes.status === 201 ? createBody.id : null;
        recordCheck('Крок 2 (створення held запису 201)', createRes.status === 201 && Boolean(createdEnrollmentId), `status=${createRes.status}, group=${activeGroup}`);

        if (createdEnrollmentId) {
            const stableIk = generateWebIdempotencyKey();
            const rHeaders1 = getWebAuthHeaders(null, testToken);
            rHeaders1['Idempotency-Key'] = stableIk;
            const regRes = await fetchWithIdempotentRetry(`${getApiBase()}/v1/enrollments/${createdEnrollmentId}/registrations`, {
                method: 'POST',
                headers: rHeaders1,
                body: JSON.stringify({})
            }, 2);
            const regBody = await regRes.json().catch(() => ({}));
            const locHeader = regRes.headers.get('Location');
            const retryHeader = regRes.headers.get('Retry-After');
            operationId = regBody?.id || null;

            appendWebOpLog(`[О4.1/О4.5] POST /registrations -> HTTP ${regRes.status}, id=${operationId}, Location="${locHeader}", Retry-After="${retryHeader}"`);
            recordCheck(
                'Крок 3 (202 + Location + Retry-After через CORS)',
                regRes.status === 202 && Boolean(operationId) && Boolean(locHeader) && locHeader.startsWith('/v1/operations/') && retryHeader !== null,
                `status=${regRes.status}, Location=${locHeader}, Retry-After=${retryHeader}`
            );

            // Повтор POST з тим самим Idempotency-Key повертає ту саму операцію без дубліката
            const rHeaders2 = getWebAuthHeaders(null, testToken);
            rHeaders2['Idempotency-Key'] = stableIk;
            const repeatRes = await fetch(`${getApiBase()}/v1/enrollments/${createdEnrollmentId}/registrations`, {
                method: 'POST',
                headers: rHeaders2,
                body: JSON.stringify({})
            });
            const repeatBody = await repeatRes.json().catch(() => ({}));
            recordCheck(
                'Крок 4 (ідемпотентний повтор операції 202)',
                repeatRes.status === 202 && repeatBody?.id === operationId,
                `repeatStatus=${repeatRes.status}, repeatId=${repeatBody?.id}`
            );

            // Перевірка захисту власності: чужий студент отримує 404 на GET /v1/operations/{op}
            const loginOther = await loginWebUser('student-3', getDemoPasswordForLogin('student-3'), { silent: true, skipRefresh: true });
            const otherToken = loginOther.body?.access_token || '';
            const foreignRes = await fetch(`${getApiBase()}${locHeader}`, {
                headers: getWebAuthHeaders(null, otherToken)
            });
            recordCheck('Крок 5 (чужа операція -> 404)', foreignRes.status === 404, `status=${foreignRes.status}`);

            // Polling операції до термінального стану з дотриманням Retry-After
            let retrySec = parseRetryAfterSeconds(retryHeader, 1.5);
            const deadline = Date.now() + 45000;
            let lastOpBody = regBody;
            updateWebAsyncOpBadge(regBody.status, `Операція ${operationId.slice(0, 8)}...: ${regBody.status}`);

            while (Date.now() < deadline) {
                await new Promise(r => setTimeout(r, Math.max(400, Math.round(retrySec * 1000))));
                const pollRes = await fetch(`${getApiBase()}${locHeader}`, {
                    headers: getWebAuthHeaders(null, testToken)
                });
                const nextRetry = pollRes.headers.get('Retry-After');
                if (nextRetry !== null) retrySec = parseRetryAfterSeconds(nextRetry, retrySec);

                if (pollRes.ok) {
                    lastOpBody = await pollRes.json().catch(() => lastOpBody);
                    updateWebAsyncOpBadge(lastOpBody.status, `Операція ${operationId.slice(0, 8)}...: ${lastOpBody.status}`);
                    appendWebOpLog(`  [О4.5 Polling] status="${lastOpBody.status}", version=${lastOpBody.version}`);
                    if (lastOpBody.status === 'succeeded' || lastOpBody.status === 'failed') {
                        terminalStatus = lastOpBody.status;
                        break;
                    }
                }
            }

            recordCheck(
                'Крок 6 (досягнення succeeded або failed та зупинка polling)',
                terminalStatus === 'succeeded' || terminalStatus === 'failed',
                `terminalStatus=${terminalStatus}, reason=${lastOpBody?.reason || '—'}`
            );

            const enrAfter = await fetch(`${getApiBase()}/v1/enrollments/${createdEnrollmentId}`, {
                headers: getWebAuthHeaders(null, testToken)
            });
            const enrAfterBody = await enrAfter.json().catch(() => ({}));
            const expectedEnrStatus = terminalStatus === 'succeeded' ? 'confirmed' : 'held';
            recordCheck(
                'Крок 7 (узгодження стану enrollment)',
                enrAfter.status === 200 && enrAfterBody?.status === expectedEnrStatus,
                `enrollment.status=${enrAfterBody?.status} (очікувався ${expectedEnrStatus})`
            );
        }
    } catch (err) {
        recordCheck('Виняток під час сценарію', false, err?.message || String(err));
    } finally {
        if (createdEnrollmentId && terminalStatus !== 'succeeded' && testToken) {
            await fetch(`${getApiBase()}/v1/enrollments/${createdEnrollmentId}/cancel`, {
                method: 'POST',
                headers: getWebAuthHeaders(null, testToken)
            }).catch(() => null);
        }

        const restoreUser = ['student-1', 'student-2', 'student-3', 'staff-1', 'deanery'].includes(prevUsername)
            ? prevUsername
            : 'student-1';
        await loginWebUser(restoreUser, getDemoPasswordForLogin(restoreUser), { silent: true }).catch(() => null);

        const failedChecks = checks.filter(c => !c.ok);
        if (failedChecks.length === 0 && checks.length === 7) {
            appendWebOpLog(`=== Сценарій Web ЛР4 УСПІШНО ЗАВЕРШЕНО (7/7 перевірок, фінал='${terminalStatus}'), сесію ${restoreUser} відновлено ===`);
        } else {
            const summary = failedChecks.map(c => `${c.step}: ${c.detail}`).join('; ');
            appendWebOpLog(`=== Сценарій Web ЛР4 ЗАВЕРШЕНО З ПОМИЛКАМИ (${checks.length - failedChecks.length}/7): ${summary} ===`);
        }
        isWebLab4ScenarioRunning = false;
    }
}

// ============================================================================
// ЧАСТИНА Б: ФУНКЦІЇ КЛІЄНТА КУРСУ «РОЗПОДІЛЕНІ ТА ПАРАЛЕЛЬНІ ОБЧИСЛЕННЯ» (О1.1–О1.5, Д1.1–Д1.4)
// ============================================================================

async function loadGroups() {
    try {
        const res = await fetch(`${getApiBase()}/v1/group-seats`, { headers: getDpcAuthHeaders() });
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const groups = await res.json();
        const tbody = document.getElementById('groupsTableBody');
        tbody.innerHTML = '';

        for (const g of groups) {
            const tr = document.createElement('tr');
            const invHolds = Boolean(g.invariant_holds ?? g.invariantHolds);
            const badgeClass = invHolds ? 'badge-ok' : 'badge-err';
            const taken = g.taken;
            const seats = g.seats;
            const badgeText = invHolds
                ? `Дотримано (${taken} <= ${seats})`
                : `ПОРУШЕНО (${taken} > ${seats})`;

            const tdId = document.createElement('td');
            const strongId = document.createElement('strong');
            strongId.textContent = g.group_id || g.groupId || '';
            tdId.appendChild(strongId);
            tr.appendChild(tdId);

            const tdTitle = document.createElement('td');
            tdTitle.textContent = g.discipline_title || g.disciplineTitle || '';
            tr.appendChild(tdTitle);

            const tdSeats = document.createElement('td');
            tdSeats.textContent = String(seats);
            tr.appendChild(tdSeats);

            const tdTaken = document.createElement('td');
            const strongTaken = document.createElement('strong');
            strongTaken.textContent = String(taken);
            tdTaken.appendChild(strongTaken);
            tr.appendChild(tdTaken);

            const tdStatus = document.createElement('td');
            const spanStatus = document.createElement('span');
            spanStatus.className = `badge ${badgeClass}`;
            spanStatus.textContent = badgeText;
            tdStatus.appendChild(spanStatus);
            tr.appendChild(tdStatus);

            tbody.appendChild(tr);
        }
    } catch (err) {
        appendLog(`Помилка завантаження груп: ${err.message}`);
    }
}

async function loadMetrics() {
    try {
        const [res, healthRes] = await Promise.all([
            fetch(`${getApiBase()}/metrics?format=json`, { headers: getDpcAuthHeaders() }),
            fetch(`${getApiBase()}/health`)
        ]);
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const data = await res.json();
        const healthData = healthRes.ok ? await healthRes.json().catch(() => ({})) : {};

        const overridesBadge = document.getElementById('testOverridesBadge');
        if (overridesBadge) {
            const enabled = Boolean(healthData.allow_test_overrides ?? data.configuration?.allow_test_overrides);
            overridesBadge.className = enabled ? 'badge badge-warn' : 'badge badge-ok';
            overridesBadge.textContent = enabled
                ? 'ALLOW_TEST_OVERRIDES=true (Тестовий стенд)'
                : 'ALLOW_TEST_OVERRIDES=false (Робочий захищений режим)';
        }

        const summary = document.getElementById('metricsSummary');
        const modeBadge = (data.configuration?.unsafe_mode ?? false)
            ? '<span class="badge badge-err">UNSAFE (Без блокувань)</span>'
            : '<span class="badge badge-ok">SAFE (Транзакційний)</span>';

        summary.innerHTML = `
            <div class="stat-box">
                <div class="stat-label">Черга / Активні / IN_FLIGHT_LIMIT (max)</div>
                <div class="stat-val" style="font-size: 14px;">${escapeHtml(data.queue_length)} / ${escapeHtml(data.in_flight ?? data.in_processing)} / ${escapeHtml(data.configuration?.in_flight_limit ?? data.configuration?.workers)} (${escapeHtml(data.max_in_flight_observed ?? '—')})</div>
            </div>
            <div class="stat-box">
                <div class="stat-label">Успішно (done) / Відмов (rejected)</div>
                <div class="stat-val">${escapeHtml(data.counters?.total_done)} / ${escapeHtml(data.counters?.total_rejected)}</div>
            </div>
            <div class="stat-box">
                <div class="stat-label">Відмов черги (HTTP 429)</div>
                <div class="stat-val">${escapeHtml(data.counters?.total_429_too_many_requests)}</div>
            </div>
            <div class="stat-box">
                <div class="stat-label">Очікування в черзі p95</div>
                <div class="stat-val">${escapeHtml(data.intervals_ms?.queue_wait_ms?.p95_ms ?? '—')} мс</div>
            </div>
            <div class="stat-box">
                <div class="stat-label">Літтл: L_теор / L_інт / L_100мс</div>
                <div class="stat-val" style="font-size: 14px;">${escapeHtml(data.littles_law?.l_theoretical_avg_queue_length)} / ${escapeHtml(data.littles_law?.l_observed_avg_queue_length)} / ${escapeHtml(data.littles_law?.l_observed_independent_sampled ?? '—')}</div>
            </div>
            <div class="stat-box">
                <div class="stat-label">Режим захисту О1.4</div>
                <div class="stat-val" style="font-size: 13px;">${modeBadge}</div>
            </div>
        `;

        document.getElementById('metricsRaw').textContent = JSON.stringify(data, null, 2);
    } catch (err) {
        appendLog(`Помилка отримання метрик: ${err.message}`);
    }
}

async function refreshAll() {
    await Promise.all([
        loadWebDisciplines(),
        readAllWebEnrollmentPages(),
        loadGroups(),
        loadMetrics()
    ]);
}

async function submitSingleEnrollment() {
    const studentId = document.getElementById('studentIdInput').value.trim();
    const groupId = document.getElementById('groupIdSelect').value;
    const resultBox = document.getElementById('singleRequestResult');

    try {
        resultBox.textContent = 'Надсилання запиту...';
        const res = await fetch(`${getApiBase()}/v1/enrollment-requests`, {
            method: 'POST',
            headers: getDpcAuthHeaders(),
            body: JSON.stringify({ student_id: studentId, group_id: groupId })
        });

        const body = await res.json().catch(() => ({}));
        if (res.status !== 202) {
            resultBox.innerHTML = `<span class="badge badge-err">Помилка HTTP ${escapeHtml(res.status)}</span> ${escapeHtml(body.detail || body.title || '')}`;
            await refreshAll();
            return;
        }

        const reqId = body.id;
        appendLog(`Прийнято заявку ${reqId} (202 Accepted, статус: ${body.status}). Очікування обробки воркером...`);

        const pollTimer = setInterval(async () => {
            const pollRes = await fetch(`${getApiBase()}/v1/enrollment-requests/${reqId}`, {
                headers: getDpcAuthHeaders()
            });
            if (!pollRes.ok) return;
            const statusData = await pollRes.json();

            const reason = statusData.rejection_reason || statusData.rejectionReason;
            const qWait = statusData.queue_wait_ms ?? statusData.queueWaitMs ?? '—';
            const proc = statusData.processing_time_ms ?? statusData.processingTimeMs ?? '—';
            const deliv = statusData.delivery_wait_ms ?? statusData.deliveryWaitMs ?? '—';

            resultBox.innerHTML = `
                <div><strong>ID заявки:</strong> ${escapeHtml(statusData.id)}</div>
                <div><strong>Статус:</strong> <span class="badge badge-warn">${escapeHtml(statusData.status)}</span></div>
                ${reason ? `<div><strong>Причина:</strong> ${escapeHtml(reason)}</div>` : ''}
                <div><strong>Очікування в черзі:</strong> ${escapeHtml(qWait)} мс |
                     <strong>Обробка:</strong> ${escapeHtml(proc)} мс |
                     <strong>Очікування видачі (GET):</strong> ${escapeHtml(deliv)} мс</div>
            `;

            if (['done', 'rejected', 'failed'].includes(statusData.status)) {
                clearInterval(pollTimer);
                appendLog(`Заявка ${reqId} завершилась у стані '${statusData.status}' (first_read_at зафіксовано).`);
                await refreshAll();
            }
        }, 250);
    } catch (err) {
        resultBox.innerHTML = `<span class="badge badge-err">Помилка мережі: ${escapeHtml(err.message)}</span>`;
    }
}

async function runStressBatch() {
    const groupId = document.getElementById('stressGroup').value;
    const count = parseInt(document.getElementById('stressCount').value, 10) || 100;

    appendLog(`Старт пакетного навантаження: ${count} одночасних запитів у групу ${groupId}...`);

    const requests = [];
    for (let i = 1; i <= count; i++) {
        const studentId = 'student-safe-' + String(((i - 1) % 20) + 1).padStart(2, '0');
        requests.push(
            fetch(`${getApiBase()}/v1/enrollment-requests`, {
                method: 'POST',
                headers: getDpcAuthHeaders(),
                body: JSON.stringify({ student_id: studentId, group_id: groupId })
            }).then(async r => ({ status: r.status, retryAfter: r.headers.get('Retry-After'), body: await r.json().catch(() => ({})) }))
        );
    }

    const healthLatencies = [];
    for (let h = 0; h < 20; h++) {
        const t0 = performance.now();
        await fetch(`${getApiBase()}/health`);
        healthLatencies.push(performance.now() - t0);
    }
    healthLatencies.sort((a, b) => a - b);
    const healthP95 = healthLatencies[Math.floor(healthLatencies.length * 0.95) - 1] || healthLatencies[0];

    const results = await Promise.all(requests);
    const code202 = results.filter(r => r.status === 202);
    const code429 = results.filter(r => r.status === 429);
    const code503 = results.filter(r => r.status === 503);

    appendLog(`Результат прийому пакета (${count} запитів): 202 Accepted = ${code202.length}, 429 Too Many Requests = ${code429.length}, 503 = ${code503.length}.`);
    appendLog(`Виміряний p95 маршруту GET /health під час пікового навантаження (О1.2): ${healthP95.toFixed(2)} мс (норма <= 100 мс).`);

    await refreshAll();

    setTimeout(async () => {
        for (const item of code202.slice(0, 30)) {
            if (item.body && item.body.id) {
                await fetch(`${getApiBase()}/v1/enrollment-requests/${item.body.id}`, { headers: getDpcAuthHeaders() });
            }
        }
        await refreshAll();
        appendLog(`Фонова обробка пакета завершена. Перевірте таблицю груп (О1.4) та метрики (О1.5).`);
    }, 3500);
}

// Дослід перевірки закону Літтла (Д1.2):
// стабільний потік ~4 запити/с протягом 60 секунд із виключенням перших 10 секунд розігріву
async function runLittlesLawExperiment() {
    const groupId = 'DISC-DPC-01';
    const totalSeconds = 60;
    const warmupSeconds = 10;
    const requestsPerSecond = 4;

    appendLog(
        `Старт досліду закону Літтла (Д1.2): ~${requestsPerSecond} зап./с протягом ${totalSeconds} с ` +
        `(перші ${warmupSeconds} с розігріву виключаються з вимірювань)...`
    );

    const resetRes = await fetch(`${getApiBase()}/v1/admin/reset?unsafeMode=false`, {
        method: 'POST',
        headers: getDpcAuthHeaders()
    });
    if (resetRes.status === 403) {
        appendLog(`[Увага] Скидання стенду вимкнено (ALLOW_TEST_OVERRIDES=false). Дослід Д1.2 виконується без скидання БД...`);
    }

    const createdIds = [];
    const postWarmupQueueLengths = [];
    let reqCounter = 0;

    for (let sec = 0; sec < totalSeconds; sec++) {
        const tickStart = performance.now();

        if (sec === warmupSeconds) {
            await fetch(`${getApiBase()}/v1/admin/reset?metricsOnly=true`, {
                method: 'POST',
                headers: getDpcAuthHeaders()
            });
            appendLog(`Розігрів (${warmupSeconds} с) завершено. Розпочато залікове вікно вимірювань (${totalSeconds - warmupSeconds} с)...`);
        }

        for (let b = 0; b < requestsPerSecond; b++) {
            reqCounter++;
            const studentId = `student-safe-${String(((reqCounter - 1) % 20) + 1).padStart(2, '0')}`;
            fetch(`${getApiBase()}/v1/enrollment-requests`, {
                method: 'POST',
                headers: getDpcAuthHeaders(),
                body: JSON.stringify({ student_id: studentId, group_id: groupId })
            })
                .then(r => r.json())
                .then(d => { if (d && d.id) createdIds.push(d.id); })
                .catch(() => {});
        }

        if (sec >= warmupSeconds) {
            await new Promise(r => setTimeout(r, 120));
            try {
                const hRes = await fetch(`${getApiBase()}/health`);
                if (hRes.ok) {
                    const hData = await hRes.json();
                    postWarmupQueueLengths.push(hData.queue_length);
                }
            } catch (_) {}
        }

        if ((sec + 1) % 10 === 0) {
            await refreshAll();
            appendLog(`Прогрес досліду Д1.2: ${sec + 1}/${totalSeconds} с виконано...`);
        }

        const elapsedTick = performance.now() - tickStart;
        if (elapsedTick < 1000) {
            await new Promise(r => setTimeout(r, 1000 - elapsedTick));
        }
    }

    const metricsRes = await fetch(`${getApiBase()}/metrics?format=json`, { headers: getDpcAuthHeaders() });
    const metricsData = await metricsRes.json();
    const ll = metricsData.littles_law;

    const mid = Math.floor(postWarmupQueueLengths.length / 2) || 1;
    const firstHalfAvg = postWarmupQueueLengths.slice(0, mid).reduce((a, b) => a + b, 0) / mid;
    const secondHalfAvg = postWarmupQueueLengths.slice(mid).reduce((a, b) => a + b, 0) / Math.max(1, postWarmupQueueLengths.length - mid);
    const clientHttpSampleAvg = postWarmupQueueLengths.length > 0
        ? postWarmupQueueLengths.reduce((a, b) => a + b, 0) / postWarmupQueueLengths.length
        : 0;
    const maxObserved = postWarmupQueueLengths.length > 0 ? Math.max(...postWarmupQueueLengths) : 0;
    const isStable = ll.queue_is_bounded && (secondHalfAvg <= firstHalfAvg + 3.0);

    appendLog(
        `Перевірка стаціонарності черги (50 с після розігріву): ` +
        `середня в 1-й половині = ${firstHalfAvg.toFixed(2)}, у 2-й половині = ${secondHalfAvg.toFixed(2)}, ` +
        `клієнтська HTTP-вибірка = ${clientHttpSampleAvg.toFixed(4)}, макс. = ${maxObserved}. ` +
        `Черга не зростає необмежено: ${isStable ? 'ТАК (стабільна)' : 'НІ'}.`
    );
    appendLog(
        `Результати закону Літтла (Д1.2): вікно = ${ll.observation_window_sec} с, ` +
        `lambda = ${ll.lambda_arrival_rate_rps} зап./с, W = ${ll.w_avg_queue_wait_sec} с, ` +
        `L_теор = ${ll.l_theoretical_avg_queue_length}, ` +
        `L_спост (точний інтеграл) = ${ll.l_observed_avg_queue_length} (розбіжність ${ll.relative_discrepancy_pct}%), ` +
        `L_спост (незалежна вибірка 100 мс, N=${ll.independent_sample_count}) = ${ll.l_observed_independent_sampled} ` +
        `(розбіжність ${ll.independent_discrepancy_pct}%).`
    );

    await new Promise(r => setTimeout(r, 1500));
    for (const id of createdIds.slice(-40)) {
        await fetch(`${getApiBase()}/v1/enrollment-requests/${id}`, { headers: getDpcAuthHeaders() });
    }
    await refreshAll();
}

async function resetEnvironment(unsafeMode) {
    try {
        const res = await fetch(`${getApiBase()}/v1/admin/reset?unsafeMode=${unsafeMode}`, {
            method: 'POST',
            headers: getDpcAuthHeaders()
        });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            const msg = `[HTTP ${res.status}] ${data.detail || data.title || 'Операція заборонена у робочому режимі (увімкніть ALLOW_TEST_OVERRIDES=true).'}`;
            appendLog(msg);
            appendWebOpLog(msg);
            return;
        }
        appendLog(`${data.message} Поточний UNSAFE_MODE = ${data.unsafe_mode}.`);
        appendWebOpLog(`Стенд скинуто до початкових значень.`);
        await refreshAll();
    } catch (err) {
        appendLog(`Помилка скидання стенду: ${err.message}`);
    }
}

window.addEventListener('DOMContentLoaded', async () => {
    // Прив'язка обробників подій до кнопок та селектів без inline обробників (О1.7, Д1.2, Web ЛР3 О3.4)
    document.getElementById('btnWebLogin')?.addEventListener('click', () => loginWebUser());
    document.getElementById('btnWebMe')?.addEventListener('click', () => loadWebMe());
    document.getElementById('btnWebLogout')?.addEventListener('click', () => logoutWebUser());
    document.getElementById('btnRunWebLab3Scenario')?.addEventListener('click', () => runWebLab3Scenario());
    document.getElementById('btnRunWebLab4Scenario')?.addEventListener('click', () => runWebLab4Scenario());
    document.getElementById('webUserSelect')?.addEventListener('change', (e) => {
        const login = e.target.value;
        const loginInput = document.getElementById('webLoginInput');
        const passInput = document.getElementById('webPasswordInput');
        if (loginInput) loginInput.value = login;
        if (passInput) passInput.value = getDemoPasswordForLogin(login);
    });

    document.getElementById('btnRefreshAll')?.addEventListener('click', () => refreshAll());
    document.getElementById('btnCreateWebEnrollment')?.addEventListener('click', () => createWebEnrollment());
    document.getElementById('btnRegisterWebEnrollmentToRoster')?.addEventListener('click', (e) => registerWebEnrollmentToRoster(null, e.currentTarget));
    document.getElementById('btnRunWebBoundaryTests')?.addEventListener('click', () => runWebBoundaryTests());
    document.getElementById('btnRunWebProblemDetailsTests')?.addEventListener('click', () => runWebProblemDetailsTests());
    document.getElementById('btnReadAllWebEnrollmentPages')?.addEventListener('click', () => readAllWebEnrollmentPages());
    document.getElementById('btnTestCorruptedCursor')?.addEventListener('click', () => testCorruptedCursor());
    document.getElementById('btnResetSafe')?.addEventListener('click', () => resetEnvironment(false));
    document.getElementById('btnResetUnsafe')?.addEventListener('click', () => resetEnvironment(true));
    document.getElementById('btnSubmitSingleEnrollment')?.addEventListener('click', () => submitSingleEnrollment());
    document.getElementById('btnRunStressBatch')?.addEventListener('click', () => runStressBatch());
    document.getElementById('btnRunLittlesLaw')?.addEventListener('click', () => runLittlesLawExperiment());

    updateWebSessionUi();
    if (currentWebAccessToken) {
        await loadWebMe(undefined, { silent: true });
    }
    await refreshAll();
    loadPendingRegistrationsFromStorage();
    if (pendingRegistrations.size > 0) {
        appendWebOpLog(`[Відновлення сесії] Виявлено ${pendingRegistrations.size} незавершених реєстрацій у відомості. Відновлюємо перевірку стану...`);
        for (const [enrollmentId] of Array.from(pendingRegistrations.entries())) {
            registerWebEnrollmentToRoster(enrollmentId);
        }
    }
    setInterval(() => {
        loadGroups();
        loadMetrics();
    }, 3000);
});
