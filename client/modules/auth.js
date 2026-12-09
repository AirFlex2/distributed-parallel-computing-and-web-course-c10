import {
    WEB_SESSION_TOKEN_KEY,
    appState,
    getApiBase,
    appendWebOpLog,
    appendWsLog,
    notifySessionChanged,
    refreshAll
} from './state.js';
import { getWebAuthHeaders } from './http.js';

export function resolveCurrentUserIdentity(user) {
    if (!user) return null;
    return user.id || user.username || user.student_id || null;
}

export function setWebSession(token, user = null, changeReason = 'session') {
    const prevUserId = resolveCurrentUserIdentity(appState.webUser);
    appState.webAccessToken = token || '';
    appState.webUser = user || null;
    const nextUserId = resolveCurrentUserIdentity(appState.webUser);

    if (typeof sessionStorage !== 'undefined') {
        if (appState.webAccessToken) {
            sessionStorage.setItem(WEB_SESSION_TOKEN_KEY, appState.webAccessToken);
        } else {
            sessionStorage.removeItem(WEB_SESSION_TOKEN_KEY);
        }
    }

    if (prevUserId !== nextUserId || (!appState.webAccessToken && changeReason === 'logout')) {
        notifySessionChanged(prevUserId, nextUserId, changeReason);
    }

    updateWebSessionUi();
}

export function updateWebSessionUi() {
    const sessionBadge = document.getElementById('webCurrentSessionBadge');
    const bannerBadge = document.getElementById('webStudentStatusBadge');
    if (appState.webUser && appState.webAccessToken) {
        if (sessionBadge) {
            sessionBadge.className = 'badge badge-ok';
            sessionBadge.textContent = `Увійшов: ${appState.webUser.username} (роль: ${appState.webUser.role}${appState.webUser.student_id ? ', студент: ' + appState.webUser.student_id : ''})`;
        }
        if (bannerBadge && appState.webUser.role === 'staff') {
            bannerBadge.textContent = `Персонал деканату: ${appState.webUser.username} (role: staff)`;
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

export async function loginWebUser(loginOverride = null, passwordOverride = null, options = {}) {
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

    setWebSession(body.access_token, body.user, 'login');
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

export async function loadWebMe(customToken = undefined, options = {}) {
    const headers = getWebAuthHeaders(null, customToken);
    const res = await fetch(`${getApiBase()}/v1/me`, { headers });
    const body = await res.json().catch(() => ({}));

    if (!res.ok) {
        if (customToken === undefined && res.status === 401) {
            setWebSession('', null, 'expired');
        }
        if (!options.silent) {
            appendWebOpLog(`[HTTP ${res.status} | GET /v1/me] Сесія недійсна: ${body.detail || body.title || 'Unauthorized'}`);
        }
        return { ok: false, status: res.status, body };
    }

    const profile = body.user ?? body;
    if (customToken === undefined) {
        setWebSession(appState.webAccessToken, profile, 'profile');
    }
    if (!options.silent) {
        appendWebOpLog(
            `[200 OK | GET /v1/me] Поточний користувач: ${profile?.username} (role=${profile?.role}, ` +
            `student_id=${profile?.student_id || 'null'}), instance=${res.headers.get('X-Instance-Id') || '—'}.`
        );
    }
    return { ok: true, status: res.status, body };
}

export async function logoutWebUser(options = {}) {
    if (!appState.webAccessToken) {
        if (!options.silent) {
            appendWebOpLog(`[Logout] Немає активного токена Web-сесії.`);
        }
        return { ok: false, status: 401 };
    }

    const revokedToken = appState.webAccessToken;
    const res = await fetch(`${getApiBase()}/v1/auth/logout`, {
        method: 'POST',
        headers: getWebAuthHeaders(null, revokedToken)
    });
    const body = await res.json().catch(() => ({}));
    setWebSession('', null, 'logout');
    appendWsLog(`[Logout] Сесію відкликано; стан сповіщень та підключення WebSocket очищено.`);

    if (!options.silent) {
        appendWebOpLog(`[HTTP ${res.status} | POST /v1/auth/logout] Вихід виконано, серверний токен відкликано.`);
    }
    if (!options.skipRefresh) {
        await refreshAll();
    }
    return { ok: res.ok, status: res.status, revokedToken, body };
}
