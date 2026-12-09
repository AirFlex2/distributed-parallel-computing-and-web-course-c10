import {
    appState,
    getApiBase,
    getDemoPasswordForLogin,
    appendLog,
    appendWebOpLog,
    refreshAll
} from './state.js';
import {
    getWebAuthHeaders,
    getDpcAuthHeaders,
    generateWebIdempotencyKey,
    parseRetryAfterSeconds,
    fetchWithIdempotentRetry
} from './http.js';
import { loginWebUser, loadWebMe, logoutWebUser } from './auth.js';
import { createWebEnrollment } from './enrollments.js';
import { updateWebAsyncOpBadge } from './registrations.js';

export async function runWebBoundaryTests() {
    appendWebOpLog(`=== Старт автотесту граничних умов Д1.1 та Д1.5 ===`);
    appendWebOpLog(`1. Перевірка вікна запису: спроба запису в DISC-WINDOW-TEST поза вікном -> 422 Unprocessable Content...`);
    await createWebEnrollment('DISC-WINDOW-TEST', 'student-2');
    appendWebOpLog(`2. Перевірка ліміту ЄКТС: студент із 20.0 ЄКТС пробує 10.5 ЄКТС (20.0 + 10.5 = 30.5 > 30.0 -> 422 Unprocessable Content)...`);
    await createWebEnrollment('DISC-ECTS-10-5-G1', 'student-ects-20');
    appendWebOpLog(`3. Перевірка ліміту ЄКТС: студент із 20.0 ЄКТС записується на 10.0 ЄКТС (20.0 + 10.0 = 30.0 <= 30.0 -> 201 Created)...`);
    await createWebEnrollment('DISC-ECTS-10-G1', 'student-ects-20');
}

export async function runWebProblemDetailsTests() {
    appendWebOpLog(`=== Старт автотесту Problem Details (401 / 400 / 422 / 404 / 409) ===`);

    const resNoAuth = await fetch(`${getApiBase()}/v1/enrollments`, {
        method: 'GET',
        headers: getWebAuthHeaders(null, '')
    });
    const bNoAuth = await resNoAuth.json().catch(() => ({}));
    appendWebOpLog(`[Тест 401 без токена] Статус=${resNoAuth.status}, error_code="${bNoAuth.error_code}", detail="${bNoAuth.detail}"`);

    await loginWebUser('student-1', getDemoPasswordForLogin('student-1'), { silent: true, skipRefresh: true });

    const res400 = await fetch(`${getApiBase()}/v1/enrollments`, {
        method: 'POST',
        headers: getWebAuthHeaders(),
        body: '{"group_id": "DISC-WEB-01"'
    });
    const b400 = await res400.json().catch(() => ({}));
    appendWebOpLog(`[Тест 400 битий JSON] Статус=${res400.status}, title="${b400.title}", error_code="${b400.error_code}"`);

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

    await createWebEnrollment('   ');
    await createWebEnrollment('DISC-DB-01', 'student-limit-max');
    await createWebEnrollment('DISC-DOES-NOT-EXIST-999');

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

let isWebLab3ScenarioRunning = false;

export async function runWebLab3Scenario() {
    if (isWebLab3ScenarioRunning) {
        appendWebOpLog(`[Web ЛР3] Сценарій уже виконується, зачекайте завершення поточного прогону.`);
        return;
    }
    isWebLab3ScenarioRunning = true;
    appendWebOpLog(`=== Старт сценарію Web ЛР3 (О3.1–О3.4): Вхід, Доступ, Ролі та Вихід ===`);

    const prevUsername = appState.webUser?.username || 'student-1';
    const checks = [];
    const recordCheck = (step, ok, detail) => {
        checks.push({ step, ok: Boolean(ok), detail });
        if (!ok) appendWebOpLog(`[ПОМИЛКА | ${step}] ${detail}`);
    };

    let createdId = null;
    let student1Token = '';
    const sourceGroup = 'DISC-SEC-03';
    const targetGroupForPatch = 'DISC-DB-01';

    try {
        const resAnon = await fetch(`${getApiBase()}/v1/enrollments`, {
            method: 'GET',
            headers: { 'X-User-Id': 'student-1', 'X-Request-ID': `web-lr3-1-${Date.now()}` }
        });
        appendWebOpLog(`[О3.1 Крок 1] Анонімний GET /v1/enrollments -> HTTP ${resAnon.status} (очікується 401).`);
        recordCheck('Крок 1 (401 без токена)', resAnon.status === 401, `Очікувався HTTP 401, отримано ${resAnon.status}`);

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
            appendWebOpLog(`[О3.2 Крок 3] Помилка створення запису: HTTP ${createRes.status} (${createBody?.error_code || createBody?.detail || 'unknown'}).`);
        }
        recordCheck(
            'Крок 3 (POST 201 + GET список + PATCH 200)',
            createRes.status === 201 && Boolean(createdId) && listStatus === 200 && listContainsCreated && patchStatus === 200,
            `create=${createRes.status}, list=${listStatus}, contains=${listContainsCreated}, patch=${patchStatus}`
        );

        const resStudentClose = await fetch(`${getApiBase()}/v1/groups/DISC-WEB-01/close`, {
            method: 'POST',
            headers: getWebAuthHeaders(null, student1Token),
            body: JSON.stringify({ reason: 'Спроба студента' })
        });
        appendWebOpLog(`[О3.2 Крок 4] Спроба student-1 (role=user) викликати POST /v1/groups/.../close -> HTTP ${resStudentClose.status} (очікується 403).`);
        recordCheck('Крок 4 (403 для role=user на /close)', resStudentClose.status === 403, `Очікувався HTTP 403, отримано ${resStudentClose.status}`);

        const login2 = await loginWebUser('student-2', getDemoPasswordForLogin('student-2'), { silent: true, skipRefresh: true });
        const student2Token = login2.body?.access_token || '';
        const list2Res = await fetch(`${getApiBase()}/v1/enrollments?limit=50`, {
            headers: getWebAuthHeaders(null, student2Token)
        });
        const list2Body = await list2Res.json().catch(() => ({}));
        const foreignVisibleInList = createdId && Array.isArray(list2Body.items) ? list2Body.items.some((x) => x.id === createdId) : false;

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
        appendWebOpLog(`[О3.2 Крок 5] student-2: список HTTP ${list2Res.status} (чужий видимий=${foreignVisibleInList}), чужий: HTTP ${foreignStatus} vs неіснуючий: HTTP ${resMissing.status}.`);
        recordCheck(
            'Крок 5 (404-паритет та ізоляція списку student-2)',
            login2.status === 200 && Boolean(createdId) && list2Res.status === 200 && !foreignVisibleInList && foreignStatus === 404 && resMissing.status === 404,
            `login2=${login2.status}, list2=${list2Res.status}, visible=${foreignVisibleInList}, foreign=${foreignStatus}, missing=${resMissing.status}`
        );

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

        const logoutRes = await logoutWebUser({ silent: true, skipRefresh: true });
        const resAfterLogout = await fetch(`${getApiBase()}/v1/me`, {
            headers: getWebAuthHeaders(null, staffToken)
        });
        appendWebOpLog(`[О3.1 Крок 7] Logout HTTP ${logoutRes.status}, GET /v1/me з відкликаним токеном -> HTTP ${resAfterLogout.status} (очікується 401).`);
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

        const restoreUser = ['student-1', 'student-2', 'student-3', 'staff-1', 'deanery'].includes(prevUsername) ? prevUsername : 'student-1';
        await loginWebUser(restoreUser, getDemoPasswordForLogin(restoreUser), { silent: true }).catch(() => null);

        const failedChecks = checks.filter(c => !c.ok);
        if (failedChecks.length === 0 && checks.length === 7) {
            appendWebOpLog(`=== Сценарій Web ЛР3 УСПІШНО ЗАВЕРШЕНО (7/7 перевірок пройдено), відновлено сесію ${restoreUser} ===`);
        } else {
            const summary = failedChecks.map(c => `${c.step}: ${c.detail}`).join('; ') || `виконано лише ${checks.length}/7 перевірок`;
            appendWebOpLog(`=== Сценарій Web ЛР3 ЗАВЕРШЕНО З ПОМИЛКАМИ (${checks.length - failedChecks.length}/7 пройдено): ${summary} ===`);
        }
        isWebLab3ScenarioRunning = false;
    }
}

let isWebLab4ScenarioRunning = false;

export async function runWebLab4Scenario() {
    if (isWebLab4ScenarioRunning) {
        appendWebOpLog('[Web ЛР4] Сценарій уже виконується, зачекайте завершення.');
        return;
    }
    isWebLab4ScenarioRunning = true;
    appendWebOpLog('=== Старт сценарію Web ЛР4 (О4.1–О4.5): Async Operation + Location + Retry-After + Polling ===');

    const prevUsername = appState.webUser?.username || 'student-1';
    const testUser = 'student-web-o21-500';
    const testGroup = 'DISC-SEC-03';
    const checks = [];
    const recordCheck = (step, ok, detail) => {
        checks.push({ step, ok: Boolean(ok), detail });
        if (!ok) appendWebOpLog(`[ПОМИЛКА | ${step}] ${detail}`);
    };

    let createdEnrollmentId = null;
    let operationId = null;
    let terminalStatus = null;
    let testToken = '';

    try {
        const loginRes = await loginWebUser(testUser, getDemoPasswordForLogin(testUser), { silent: true, skipRefresh: true });
        testToken = loginRes.body?.access_token || '';
        recordCheck('Крок 1 (вхід тестового студента)', loginRes.status === 200 && Boolean(testToken), `status=${loginRes.status}`);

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

            const loginOther = await loginWebUser('student-3', getDemoPasswordForLogin('student-3'), { silent: true, skipRefresh: true });
            const otherToken = loginOther.body?.access_token || '';
            const foreignRes = await fetch(`${getApiBase()}${locHeader}`, {
                headers: getWebAuthHeaders(null, otherToken)
            });
            recordCheck('Крок 5 (чужа операція -> 404)', foreignRes.status === 404, `status=${foreignRes.status}`);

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

        const restoreUser = ['student-1', 'student-2', 'student-3', 'staff-1', 'deanery'].includes(prevUsername) ? prevUsername : 'student-1';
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

export async function runStressBatch() {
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

export async function runLittlesLawExperiment() {
    const groupId = 'DISC-DPC-01';
    const totalSeconds = 60;
    const warmupSeconds = 10;
    const requestsPerSecond = 4;

    appendLog(`Старт досліду закону Літтла (Д1.2): ~${requestsPerSecond} зап./с протягом ${totalSeconds} с (перші ${warmupSeconds} с розігріву виключаються з вимірювань)...`);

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
