import {
    appState,
    escapeHtml,
    getApiBase,
    appendWsLog,
    registerSessionChangeListener
} from './state.js';
import { getWebAuthHeaders } from './http.js';

/**
 * Створює ізольований рушій безпропускного відновлення та впорядкованого застосування сповіщень (Web О5.3):
 *  - суворо монотонний неперервний курсор (lastAppliedPos -> lastAppliedPos + 1 без перестрибувань);
 *  - серіалізована черга операцій (жодних гонок між паралельними WS-кадрами та дочитуванням);
 *  - явна обробка HTTP/JSON помилок без підстановки порожніх списків чи втрати sync;
 *  - буферизація позачергових кадрів до закриття пропусків і повторні спроби за помилки історії;
 *  - ізоляція користувачів і відкидання застарілих асинхронних відповідей через epoch.
 */
export function createNotificationEngine({
    fetchHead,
    fetchAfter,
    pageLimit = 50,
    onApply = () => {},
    onCursorChange = () => {},
    onReset = () => {},
    onError = () => {},
    scheduleRetry = null
}) {
    let epoch = 0;
    let currentUserId = null;
    let lastAppliedPos = 0;
    let needsSync = false;
    let queue = Promise.resolve();
    let retryHandle = null;

    const pendingBuffer = new Map();
    const appliedItems = new Map();

    function clearRetry() {
        if (retryHandle !== null && typeof clearTimeout === 'function') {
            clearTimeout(retryHandle);
            retryHandle = null;
        }
    }

    function applyContiguousSingle(item, expectedEpoch) {
        if (expectedEpoch !== epoch) return false;
        const pos = Number(item?.position);
        if (!Number.isInteger(pos) || pos <= 0) return false;

        if (pos <= lastAppliedPos || appliedItems.has(pos)) {
            return false; // Ідемпотентна дедуплікація без повторного застосування
        }
        if (pos !== lastAppliedPos + 1) {
            // Заборонено пересувати курсор крізь пропущену позицію!
            pendingBuffer.set(pos, item);
            return false;
        }

        appliedItems.set(pos, item);
        lastAppliedPos = pos;
        onCursorChange(lastAppliedPos, currentUserId);
        onApply(item, lastAppliedPos);
        return true;
    }

    function drainBufferedContiguous(expectedEpoch) {
        let progressed = 0;
        while (expectedEpoch === epoch && pendingBuffer.has(lastAppliedPos + 1)) {
            const nextItem = pendingBuffer.get(lastAppliedPos + 1);
            pendingBuffer.delete(lastAppliedPos + 1);
            if (applyContiguousSingle(nextItem, expectedEpoch)) {
                progressed++;
            }
        }
        return progressed;
    }

    async function runCatchUpInternal(targetInclusive, expectedEpoch) {
        if (expectedEpoch !== epoch) return { ok: false, stale: true };

        drainBufferedContiguous(expectedEpoch);
        if (targetInclusive !== null && lastAppliedPos >= targetInclusive && pendingBuffer.size === 0) {
            needsSync = false;
            return { ok: true, applied: 0, cursor: lastAppliedPos };
        }

        let appliedTotal = 0;
        let nextAfter = lastAppliedPos;

        while (expectedEpoch === epoch) {
            const pageItems = await fetchAfter(nextAfter, pageLimit);
            if (expectedEpoch !== epoch) return { ok: false, stale: true };

            if (!Array.isArray(pageItems)) {
                throw new Error('Некоректний формат відповіді історії сповіщень (items не є масивом).');
            }

            if (pageItems.length === 0) {
                break;
            }

            const sorted = [...pageItems].sort((a, b) => Number(a.position) - Number(b.position));
            let maxPagePos = nextAfter;

            for (const item of sorted) {
                if (expectedEpoch !== epoch) return { ok: false, stale: true };
                const p = Number(item?.position);
                if (!Number.isInteger(p) || p <= 0) {
                    throw new Error(`Некоректна позиція сповіщення у відповіді історії: ${item?.position}`);
                }
                if (p > maxPagePos) {
                    maxPagePos = p;
                }
                if (p <= lastAppliedPos) {
                    continue;
                }
                if (p === lastAppliedPos + 1) {
                    if (applyContiguousSingle(item, expectedEpoch)) {
                        appliedTotal++;
                    }
                    appliedTotal += drainBufferedContiguous(expectedEpoch);
                } else {
                    pendingBuffer.set(p, item);
                }
            }

            if (maxPagePos <= nextAfter) {
                break;
            }
            nextAfter = maxPagePos;

            if (targetInclusive !== null && lastAppliedPos >= targetInclusive && pendingBuffer.size === 0) {
                break;
            }
            if (pageItems.length < pageLimit) {
                break;
            }
        }

        if (expectedEpoch !== epoch) return { ok: false, stale: true };

        appliedTotal += drainBufferedContiguous(expectedEpoch);

        // Якщо буфер досі не порожній або відома ціль head ще не досягнута — синхронізація неповна
        const reachedTarget = targetInclusive === null || lastAppliedPos >= targetInclusive;
        if (!reachedTarget || pendingBuffer.size > 0) {
            needsSync = true;
            const err = new Error(
                `Неповне відновлення стрічки: cursor=${lastAppliedPos}, expected=${targetInclusive ?? 'latest'}, buffered=${pendingBuffer.size}`
            );
            onError(err);
            return { ok: false, error: err, cursor: lastAppliedPos };
        }

        needsSync = false;
        clearRetry();
        return { ok: true, applied: appliedTotal, cursor: lastAppliedPos };
    }

    function enqueue(fn) {
        const resultPromise = queue.then(() => fn());
        queue = resultPromise.catch(() => {});
        return resultPromise;
    }

    function triggerRetryIfNeeded(expectedEpoch) {
        if (expectedEpoch !== epoch || !needsSync || retryHandle !== null) return;
        const doRetry = () => {
            retryHandle = null;
            if (expectedEpoch !== epoch || !needsSync) return;
            void syncToHead();
        };
        if (typeof scheduleRetry === 'function') {
            scheduleRetry(doRetry);
        } else if (typeof setTimeout === 'function') {
            retryHandle = setTimeout(doRetry, 1500);
        }
    }

    function rewindToZeroForServerReset() {
        lastAppliedPos = 0;
        pendingBuffer.clear();
        appliedItems.clear();
        onReset(0, currentUserId);
    }

    function resetForUser(userId, persistedPos = 0) {
        epoch++;
        clearRetry();
        currentUserId = userId || null;
        lastAppliedPos = Number.isInteger(persistedPos) && persistedPos >= 0 ? persistedPos : 0;
        needsSync = false;
        pendingBuffer.clear();
        appliedItems.clear();
        onReset(lastAppliedPos, currentUserId);
    }

    function handleServerReset(reason = 'admin_reset') {
        const expectedEpoch = epoch;
        return enqueue(async () => {
            if (expectedEpoch !== epoch) return { ok: false, stale: true };
            clearRetry();
            rewindToZeroForServerReset();
            needsSync = false;
            return { ok: true, cursor: 0, reason };
        });
    }

    function syncToHead() {
        const expectedEpoch = epoch;
        return enqueue(async () => {
            if (expectedEpoch !== epoch) return { ok: false, stale: true };
            needsSync = true;
            try {
                const headPos = await fetchHead();
                if (expectedEpoch !== epoch) return { ok: false, stale: true };
                if (!Number.isInteger(headPos) || headPos < 0) {
                    throw new Error(`Некоректне значення head position: ${headPos}`);
                }
                if (headPos < lastAppliedPos) {
                    rewindToZeroForServerReset();
                }
                const target = pendingBuffer.size > 0
                    ? Math.max(headPos, ...pendingBuffer.keys())
                    : headPos;
                const res = await runCatchUpInternal(target, expectedEpoch);
                if (!res.ok && !res.stale) {
                    triggerRetryIfNeeded(expectedEpoch);
                }
                return res;
            } catch (err) {
                if (expectedEpoch !== epoch) return { ok: false, stale: true };
                needsSync = true;
                onError(err);
                triggerRetryIfNeeded(expectedEpoch);
                return { ok: false, error: err, cursor: lastAppliedPos };
            }
        });
    }

    function handleIncomingFrame(frame) {
        const expectedEpoch = epoch;
        const pos = Number(frame?.position);
        if (!Number.isInteger(pos) || pos <= 0) {
            return Promise.resolve({ ok: true, ignored: true });
        }

        return enqueue(async () => {
            if (expectedEpoch !== epoch) return { ok: false, stale: true };

            if (pos <= lastAppliedPos || appliedItems.has(pos)) {
                return { ok: true, duplicate: true, cursor: lastAppliedPos };
            }

            if (pos === lastAppliedPos + 1) {
                applyContiguousSingle(frame, expectedEpoch);
                drainBufferedContiguous(expectedEpoch);
                if (pendingBuffer.size === 0 && !needsSync) {
                    return { ok: true, applied: 1, cursor: lastAppliedPos };
                }
            } else {
                pendingBuffer.set(pos, frame);
                needsSync = true;
            }

            try {
                const maxTarget = pendingBuffer.size > 0
                    ? Math.max(pos, ...pendingBuffer.keys())
                    : pos;
                const res = await runCatchUpInternal(maxTarget, expectedEpoch);
                if (!res.ok && !res.stale) {
                    triggerRetryIfNeeded(expectedEpoch);
                }
                return res;
            } catch (err) {
                if (expectedEpoch !== epoch) return { ok: false, stale: true };
                needsSync = true;
                onError(err);
                triggerRetryIfNeeded(expectedEpoch);
                return { ok: false, error: err, cursor: lastAppliedPos };
            }
        });
    }

    return {
        resetForUser,
        handleServerReset,
        syncToHead,
        handleIncomingFrame,
        getState: () => ({
            epoch,
            userId: currentUserId,
            lastAppliedPos,
            needsSync,
            bufferedPositions: Array.from(pendingBuffer.keys()).sort((a, b) => a - b),
            appliedItems: Array.from(appliedItems.values()).sort((a, b) => Number(a.position) - Number(b.position))
        })
    };
}

// --- Браузерний WebSocket-контролер (використовує єдиний session та NotificationEngine) ---

let activeWebSocket = null;
let wsReconnectTimer = null;
let wsReconnectAttempt = 0;
let manualWsDisconnectRequested = false;

function getWsStorageKey(userId = null) {
    const uid = userId || appState.webUser?.id || appState.webUser?.username || 'anon';
    return `c10_ws_last_pos_${uid}`;
}

function readStoredCursorForUser(userId) {
    if (!userId) return 0;
    const raw = localStorage.getItem(getWsStorageKey(userId));
    const n = raw ? Number(raw) : 0;
    return Number.isInteger(n) && n >= 0 ? n : 0;
}

function saveCursorForUser(pos, userId) {
    if (userId) {
        localStorage.setItem(getWsStorageKey(userId), String(pos));
    }
    const lbl = document.getElementById('wsLastPositionLabel');
    if (lbl) lbl.textContent = `Позиція: ${pos}`;
}

function updateWsStatusBadge(kind, text) {
    const badge = document.getElementById('wsStatusBadge');
    if (!badge) return;
    badge.textContent = text;
    badge.className = 'badge ' + (kind === 'ok' ? 'badge-ok' : (kind === 'err' || kind === 'revoked' ? 'badge-err' : 'badge-warn'));
}

function stopWsReconnectTimer() {
    if (wsReconnectTimer) {
        clearTimeout(wsReconnectTimer);
        wsReconnectTimer = null;
    }
}

function renderNotificationsTable() {
    const tbody = document.getElementById('wsNotificationsBody');
    if (!tbody) return;
    tbody.innerHTML = '';
    const sorted = notificationEngine.getState().appliedItems.slice().reverse();
    for (const item of sorted.slice(0, 30)) {
        const tr = document.createElement('tr');
        tr.innerHTML = `<td><strong>#${item.position}</strong></td><td><code>${escapeHtml(item.kind)}</code></td><td><strong>${escapeHtml(item.title || '')}</strong><br><span style="color:#475569;">${escapeHtml(item.message || JSON.stringify(item.payload || {}))}</span></td><td style="font-size:11px;">${escapeHtml(item.created_at || '')}</td>`;
        tbody.appendChild(tr);
    }
}

async function browserFetchHead() {
    const res = await fetch(`${getApiBase()}/v1/me/notifications/head`, { headers: getWebAuthHeaders() });
    if (!res.ok) {
        throw new Error(`HTTP ${res.status} при читанні /v1/me/notifications/head`);
    }
    const data = await res.json();
    return Number(data.position ?? 0);
}

async function browserFetchAfter(afterPos, limit = 50) {
    const url = new URL(`${getApiBase()}/v1/me/notifications`);
    url.searchParams.set('after', String(afterPos));
    url.searchParams.set('limit', String(limit));
    const res = await fetch(url.toString(), { headers: getWebAuthHeaders() });
    if (!res.ok) {
        throw new Error(`HTTP ${res.status} при читанні /v1/me/notifications?after=${afterPos}`);
    }
    const data = await res.json();
    if (!data || !Array.isArray(data.items)) {
        throw new Error('Некоректний JSON історії сповіщень (відсутній масив items)');
    }
    return data.items;
}

export const notificationEngine = createNotificationEngine({
    fetchHead: browserFetchHead,
    fetchAfter: browserFetchAfter,
    pageLimit: 50,
    onApply: (item, newPos) => {
        renderNotificationsTable();
        appendWsLog(`[Сповіщення #${item.position}] ${item.kind}: ${item.title || item.message || ''}`);
        saveCursorForUser(newPos, notificationEngine.getState().userId);
    },
    onCursorChange: (pos, userId) => saveCursorForUser(pos, userId),
    onReset: (pos) => {
        const lbl = document.getElementById('wsLastPositionLabel');
        if (lbl) lbl.textContent = `Позиція: ${pos}`;
        const tbody = document.getElementById('wsNotificationsBody');
        if (tbody) tbody.innerHTML = '';
    },
    onError: (err) => appendWsLog(`[Помилка sync] ${err.message}`)
});

export function closeActiveWebSocket(reason = 'reset') {
    manualWsDisconnectRequested = true;
    stopWsReconnectTimer();
    if (activeWebSocket) {
        const ws = activeWebSocket;
        activeWebSocket = null;
        try {
            if (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING) {
                ws.close(1000, reason);
            }
        } catch { /* ignore close error */ }
    }
}

export function handleAuthSessionChanged(prevUserId, nextUserId, reason) {
    closeActiveWebSocket(reason);
    const persisted = nextUserId ? readStoredCursorForUser(nextUserId) : 0;
    notificationEngine.resetForUser(nextUserId, persisted);

    if (reason === 'logout') {
        updateWsStatusBadge('revoked', 'WS: Сесію відкликано (logout)');
    } else {
        updateWsStatusBadge('warn', nextUserId ? 'WS: Зміна користувача, очікує підключення' : 'WS: Відключено');
    }
}

registerSessionChangeListener(handleAuthSessionChanged);

export async function connectNotificationWs() {
    if (!appState.webAccessToken) {
        appendWsLog('[WS] Потрібен вхід (POST /v1/auth/login) перед отриманням одноразового квитка.');
        return;
    }

    const currentUid = appState.webUser?.id || appState.webUser?.username || appState.webUser?.student_id || null;
    if (notificationEngine.getState().userId !== currentUid) {
        notificationEngine.resetForUser(currentUid, readStoredCursorForUser(currentUid));
    }

    manualWsDisconnectRequested = false;
    stopWsReconnectTimer();
    if (activeWebSocket && activeWebSocket.readyState <= WebSocket.OPEN) {
        activeWebSocket.onclose = null;
        activeWebSocket.close();
        activeWebSocket = null;
    }

    const ticketRes = await fetch(`${getApiBase()}/v1/ws-tickets`, {
        method: 'POST',
        headers: getWebAuthHeaders()
    });
    const ticketBody = await ticketRes.json().catch(() => ({}));
    if (!ticketRes.ok || !ticketBody.ticket) {
        updateWsStatusBadge('err', `WS: Помилка квитка (${ticketRes.status})`);
        appendWsLog(`[WS] POST /v1/ws-tickets -> HTTP ${ticketRes.status}: ${ticketBody.detail || 'Помилка'}`);
        return;
    }

    const wsBase = getApiBase().replace(/^http:/i, 'ws:').replace(/^https:/i, 'wss:');
    const wsUrl = `${wsBase}/v1/ws?ticket=${encodeURIComponent(ticketBody.ticket)}`;
    const connectEpoch = notificationEngine.getState().epoch;
    const ws = new WebSocket(wsUrl);
    activeWebSocket = ws;
    updateWsStatusBadge('warn', 'WS: Підключення...');

    ws.onopen = async () => {
        if (connectEpoch !== notificationEngine.getState().epoch) {
            ws.close(1000, 'stale session');
            return;
        }
        wsReconnectAttempt = 0;
        updateWsStatusBadge('ok', 'WS: Підключено (catch-up...)');
        appendWsLog(`[WS] 101 Switching Protocols! Одноразовий квиток використано. Старт catch-up...`);
        const syncRes = await notificationEngine.syncToHead();
        if (syncRes.ok && connectEpoch === notificationEngine.getState().epoch) {
            const cur = notificationEngine.getState().lastAppliedPos;
            updateWsStatusBadge('ok', `WS: Підключено (pos=${cur})`);
        }
    };

    ws.onmessage = async (evt) => {
        if (connectEpoch !== notificationEngine.getState().epoch) return;
        let frame = null;
        try {
            frame = JSON.parse(evt.data);
        } catch {
            appendWsLog(`[WS] Некоректний JSON кадру: ${String(evt.data).slice(0, 120)}`);
            return;
        }

        if (frame.type === 'hello') {
            appendWsLog(`[WS hello] gateway=${frame.gateway}, conn=${frame.connection_id}, user=${frame.user_id}`);
            return;
        }
        if (frame.type === 'session.revoked' || frame.kind === 'session.revoked') {
            appendWsLog(`[WS] Отримано сигнал відкликання сесії (${frame.reason || 'logout'}).`);
            return;
        }
        if (frame.type === 'notifications.reset' || frame.kind === 'notifications.reset') {
            await notificationEngine.handleServerReset(frame.reason || 'admin_reset');
            updateWsStatusBadge('ok', 'WS: Підключено (pos=0)');
            appendWsLog('[WS] Отримано сигнал скидання стрічки (notifications.reset); курсор скинуто на 0.');
            await notificationEngine.syncToHead();
            return;
        }
        if (Number(frame.position) > 0) {
            await notificationEngine.handleIncomingFrame(frame);
            const cur = notificationEngine.getState().lastAppliedPos;
            updateWsStatusBadge('ok', `WS: Підключено (pos=${cur})`);
        }
    };

    ws.onclose = (evt) => {
        if (activeWebSocket === ws) activeWebSocket = null;
        if (connectEpoch !== notificationEngine.getState().epoch) return;

        if (evt.code === 1008) {
            updateWsStatusBadge('revoked', 'WS: Закрито 1008 (сесію відкликано)');
            appendWsLog(`[WS close 1008] З'єднання закрито шлюзом через logout/відкликання. Повторне підключення зупинено.`);
            return;
        }
        if (manualWsDisconnectRequested) {
            updateWsStatusBadge('warn', 'WS: Відключено вручну');
            return;
        }

        if (evt.code === 1012) {
            appendWsLog(`[WS close 1012] Шлюз перезавантажується (Service Restart). Перепідключення через інший шлюз...`);
        } else {
            appendWsLog(`[WS close ${evt.code}] Причина: ${evt.reason || 'розрив'}.`);
        }

        wsReconnectAttempt++;
        const baseDelay = Math.min(8000, 400 * Math.pow(2, Math.min(4, wsReconnectAttempt - 1)));
        const delayMs = baseDelay + Math.floor(Math.random() * 250);
        updateWsStatusBadge('warn', `WS: Reconnect через ${(delayMs / 1000).toFixed(1)} с...`);
        wsReconnectTimer = setTimeout(() => {
            if (!manualWsDisconnectRequested && appState.webAccessToken) {
                connectNotificationWs();
            }
        }, delayMs);
    };
}

export function disconnectNotificationWs() {
    closeActiveWebSocket('manual disconnect');
    updateWsStatusBadge('warn', 'WS: Відключено вручну');
    appendWsLog('[WS] Клієнт відключений користувачем.');
}

export async function loadNotificationHistoryManual() {
    if (!appState.webAccessToken) {
        appendWsLog('[Історія] Потрібен вхід (POST /v1/auth/login).');
        return;
    }
    const res = await notificationEngine.syncToHead();
    if (res.ok) {
        appendWsLog(`[Історія] Синхронізовано, поточна позиція #${res.cursor}.`);
    }
}

export async function watchSelectedGroup() {
    if (!appState.webAccessToken) {
        appendWsLog('[Watch] Спочатку увійдіть як студент.');
        return;
    }
    const groupId = document.getElementById('webGroupIdSelect')?.value || 'DISC-WEB-01';
    const res = await fetch(`${getApiBase()}/v1/groups/${encodeURIComponent(groupId)}/watch`, {
        method: 'POST',
        headers: getWebAuthHeaders()
    });
    const body = await res.json().catch(() => ({}));
    appendWsLog(`[Watch ${res.status}] Підписка на групу ${groupId}: ${JSON.stringify(body)}`);
}
