export const WEB_SESSION_TOKEN_KEY = 'c10_web_access_token';

const sessionChangeListeners = new Set();

export const appState = {
    webAccessToken: (typeof sessionStorage !== 'undefined' ? sessionStorage.getItem(WEB_SESSION_TOKEN_KEY) : '') || '',
    webUser: null,
    lastCreatedHeldEnrollmentId: null,
    activeRegistrations: new Set(),
    pendingRegistrations: new Map(),
    completedTerminalRegistrations: new Map(),
    refreshAllHandler: async () => {}
};

export function registerSessionChangeListener(fn) {
    sessionChangeListeners.add(fn);
}

export function notifySessionChanged(prevUserId, nextUserId, reason) {
    for (const fn of sessionChangeListeners) {
        fn(prevUserId, nextUserId, reason);
    }
}

export function setRefreshAllHandler(fn) {
    appState.refreshAllHandler = fn;
}

export function refreshAll() {
    return appState.refreshAllHandler();
}

export function escapeHtml(str) {
    if (str === null || str === undefined) return '';
    return String(str)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#039;');
}

export function getApiBase() {
    return document.getElementById('apiUrl').value.replace(/\/+$/, '');
}

export function getDemoPasswordForLogin(login) {
    if (!login) return 'StudentPass2026!';
    const norm = String(login).trim().toLowerCase();
    return (norm === 'staff-1' || norm === 'deanery') ? 'StaffPass2026!' : 'StudentPass2026!';
}

export function getSelectedStudentId() {
    if (appState.webUser && appState.webUser.student_id) {
        return appState.webUser.student_id;
    }
    const loginEl = document.getElementById('webLoginInput');
    return loginEl ? loginEl.value.trim() : 'student-1';
}

export function appendLog(message) {
    const box = document.getElementById('experimentLog');
    if (!box) return;
    const time = new Date().toLocaleTimeString('uk-UA', { hour12: false });
    box.textContent = `[${time}] ${message}\n` + box.textContent;
}

export function appendWebOpLog(message) {
    const box = document.getElementById('webMainOpResult');
    if (!box) return;
    const time = new Date().toLocaleTimeString('uk-UA', { hour12: false });
    box.textContent = `[${time}] ${message}\n` + box.textContent;
}

export function appendWebCursorLog(message) {
    const box = document.getElementById('webCursorLog');
    if (!box) return;
    const time = new Date().toLocaleTimeString('uk-UA', { hour12: false });
    box.textContent = `[${time}] ${message}\n` + box.textContent;
}

export function appendWsLog(msg) {
    const box = document.getElementById('wsClientLog');
    if (!box) return;
    const t = new Date().toLocaleTimeString('uk-UA', { hour12: false });
    box.textContent = `[${t}] ${msg}\n` + box.textContent;
}
