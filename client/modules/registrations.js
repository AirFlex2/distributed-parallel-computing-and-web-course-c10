import {
    appState,
    getApiBase,
    appendWebOpLog,
    refreshAll
} from './state.js';
import {
    getWebAuthHeaders,
    parseRetryAfterSeconds,
    fetchWithIdempotentRetry
} from './http.js';

export function isRegistrationBusy(id) {
    return appState.activeRegistrations.has(id) || appState.pendingRegistrations.has(id);
}

export function savePendingRegistrationsToStorage() {
    try {
        const obj = {};
        for (const [k, v] of appState.pendingRegistrations.entries()) {
            obj[k] = v;
        }
        localStorage.setItem('c10_pending_registrations', JSON.stringify(obj));
    } catch { /* ignore storage errors */ }
}

export function loadPendingRegistrationsFromStorage() {
    try {
        const raw = localStorage.getItem('c10_pending_registrations');
        if (!raw) return;
        const obj = JSON.parse(raw);
        for (const [k, v] of Object.entries(obj)) {
            if (v && (v.operationId || v.requestId)) {
                appState.pendingRegistrations.set(k, v);
            }
        }
    } catch { /* ignore storage errors */ }
}

export function updateWebAsyncOpBadge(status, labelText) {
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

export function setEnrollmentRowButtonsDisabled(enrollmentId, disabled) {
    const rows = document.querySelectorAll(`tr[data-enrollment-id="${enrollmentId}"]`);
    rows.forEach(tr => {
        tr.querySelectorAll('button').forEach(btn => {
            btn.disabled = disabled;
        });
    });
}

export async function registerWebEnrollmentToRoster(enrollmentId = null, triggerBtn = null) {
    const targetId = enrollmentId || appState.lastCreatedHeldEnrollmentId;
    if (!targetId) {
        appendWebOpLog('Помилка: не вказано ідентифікатор Web-запису для реєстрації.');
        return;
    }

    if (appState.activeRegistrations.has(targetId)) {
        appendWebOpLog(`Реєстрація для запису ${targetId} вже виконується. Зачекайте завершення.`);
        return;
    }

    if (appState.completedTerminalRegistrations.has(targetId)) {
        const prev = appState.completedTerminalRegistrations.get(targetId);
        appendWebOpLog(
            `[Увага] Операція для запису ${targetId} вже завершилася в термінальному стані '${prev.status}' (operationId=${prev.operationId || prev.requestId}).\n` +
            `Використовується постійний ключ '${prev.ik}', тому повторне надсилання не створює дублікат.`
        );
        return;
    }

    appState.activeRegistrations.add(targetId);
    setEnrollmentRowButtonsDisabled(targetId, true);

    const btnReg = document.getElementById('btnRegisterWebEnrollmentToRoster');
    const isTargetTopBtn = (targetId === appState.lastCreatedHeldEnrollmentId);

    if (triggerBtn) triggerBtn.disabled = true;
    if (btnReg && isTargetTopBtn) btnReg.disabled = true;

    try {
        let ik = `ik-reg-${targetId}`;
        let operationId = null;
        let pollUrl = null;
        let retryAfterSec = 1.5;

        if (appState.pendingRegistrations.has(targetId)) {
            const pending = appState.pendingRegistrations.get(targetId);
            operationId = pending.operationId || pending.requestId;
            ik = pending.ik || ik;
            pollUrl = pending.operationLocation || `/v1/operations/${operationId}`;
            retryAfterSec = pending.retryAfterSec || 1.5;
            updateWebAsyncOpBadge(pending.lastStatus || 'pending', `Операція ${String(operationId).slice(0, 8)}...: ${pending.lastStatus || 'pending'}`);
            appendWebOpLog(`[Відновлення/Повтор] Перевірка існуючої операції ${operationId} (${pollUrl}) для запису ${targetId}...`);
        } else {
            appendWebOpLog(`[1/3] Реєстрація Web-запису ${targetId} у відомості деканату (POST /v1/enrollments/${targetId}/registrations)...`);
            const postHeaders = getWebAuthHeaders();
            postHeaders['Idempotency-Key'] = ik;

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

            const initialState = rawBody.status || 'pending';
            appState.pendingRegistrations.set(targetId, {
                operationId,
                requestId: operationId,
                operationLocation: pollUrl,
                retryAfterSec,
                lastStatus: initialState,
                isLegacyQueue: pollUrl.includes('/enrollment-requests/'),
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

            const pendingEntry = appState.pendingRegistrations.get(targetId);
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
            appState.pendingRegistrations.delete(targetId);
            savePendingRegistrationsToStorage();
            appState.completedTerminalRegistrations.set(targetId, {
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
        appState.pendingRegistrations.delete(targetId);
        savePendingRegistrationsToStorage();

        appState.completedTerminalRegistrations.set(targetId, {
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
            appState.lastCreatedHeldEnrollmentId = null;
        }

        await refreshAll();
    } catch (err) {
        appendWebOpLog(`Помилка реєстрації у відомості: ${err.message}`);
    } finally {
        appState.activeRegistrations.delete(targetId);
        if (!isRegistrationBusy(targetId)) {
            setEnrollmentRowButtonsDisabled(targetId, false);
            if (triggerBtn) triggerBtn.disabled = false;
            if (btnReg && isTargetTopBtn) btnReg.disabled = false;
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
