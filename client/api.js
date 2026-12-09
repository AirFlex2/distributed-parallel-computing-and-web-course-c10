// Клієнтський модуль взаємодії з API сервісу запису на дисципліни (Тема С10: Web + РПО, ЛР1–ЛР6)
// Модульна точка входу (ES6 modules без сторонніх фреймворків).

import {
    appState,
    getDemoPasswordForLogin,
    appendWebOpLog,
    setRefreshAllHandler,
    refreshAll
} from './modules/state.js';
import { loginWebUser, loadWebMe, logoutWebUser, updateWebSessionUi } from './modules/auth.js';
import {
    loadWebDisciplines,
    createWebEnrollment,
    readAllWebEnrollmentPages,
    testCorruptedCursor
} from './modules/enrollments.js';
import {
    loadPendingRegistrationsFromStorage,
    registerWebEnrollmentToRoster
} from './modules/registrations.js';
import {
    connectNotificationWs,
    disconnectNotificationWs,
    loadNotificationHistoryManual,
    watchSelectedGroup
} from './modules/notifications.js';
import {
    loadFeatureFlags,
    createStandaloneSecondChoice,
    loadSecondChoices
} from './modules/second-choice.js';
import {
    loadGroups,
    loadMetrics,
    submitSingleEnrollment,
    resetEnvironment
} from './modules/dpc.js';
import {
    refreshStreamVsBatch,
    refreshCoordinatorAndHistory
} from './modules/analytics.js';
import {
    runWebBoundaryTests,
    runWebProblemDetailsTests,
    runWebLab3Scenario,
    runWebLab4Scenario,
    runStressBatch,
    runLittlesLawExperiment
} from './modules/experiments.js';

setRefreshAllHandler(async () => {
    await Promise.all([
        loadWebDisciplines(),
        readAllWebEnrollmentPages(),
        loadGroups(),
        loadMetrics()
    ]);
});

window.addEventListener('DOMContentLoaded', async () => {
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

    document.getElementById('btnWsConnect')?.addEventListener('click', () => connectNotificationWs());
    document.getElementById('btnWsDisconnect')?.addEventListener('click', () => disconnectNotificationWs());
    document.getElementById('btnLoadNotificationsHistory')?.addEventListener('click', () => loadNotificationHistoryManual());
    document.getElementById('btnWatchSelectedGroup')?.addEventListener('click', () => watchSelectedGroup());
    document.getElementById('btnCreateStandaloneSecondChoice')?.addEventListener('click', () => createStandaloneSecondChoice());
    document.getElementById('btnRefreshSecondChoices')?.addEventListener('click', () => loadSecondChoices());
    document.getElementById('btnRefreshStreamVsBatch')?.addEventListener('click', () => refreshStreamVsBatch());
    document.getElementById('btnRefreshCoordinatorState')?.addEventListener('click', () => refreshCoordinatorAndHistory());

    updateWebSessionUi();
    await loadFeatureFlags();
    if (appState.webAccessToken) {
        await loadWebMe(undefined, { silent: true });
        await loadSecondChoices();
        connectNotificationWs();
    }
    await refreshAll();
    loadPendingRegistrationsFromStorage();
    if (appState.pendingRegistrations.size > 0) {
        appendWebOpLog(`[Відновлення сесії] Виявлено ${appState.pendingRegistrations.size} незавершених реєстрацій у відомості. Відновлюємо перевірку стану...`);
        for (const [enrollmentId] of Array.from(appState.pendingRegistrations.entries())) {
            registerWebEnrollmentToRoster(enrollmentId);
        }
    }
    setInterval(() => {
        loadGroups();
        loadMetrics();
    }, 3000);
});
