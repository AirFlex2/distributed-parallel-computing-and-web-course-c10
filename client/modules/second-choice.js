import {
    appState,
    escapeHtml,
    getApiBase,
    appendWebOpLog
} from './state.js';
import { getWebAuthHeaders, generateWebIdempotencyKey } from './http.js';

export async function loadFeatureFlags() {
    const res = await fetch(`${getApiBase()}/v1/features`).catch(() => null);
    if (!res || !res.ok) return;
    const data = await res.json().catch(() => ({}));
    const badge = document.getElementById('featureSecondChoiceBadge');
    if (badge) {
        badge.className = `badge ${data.second_choice_enabled ? 'badge-ok' : 'badge-warn'}`;
        badge.textContent = `SECOND_CHOICE=${data.second_choice_enabled ? 'true (ЛР6)' : 'false (v1)'}`;
    }
}

export async function createStandaloneSecondChoice() {
    if (!appState.webAccessToken) {
        appendWebOpLog('[ЛР6] Спочатку виконайте вхід (POST /v1/auth/login).');
        return;
    }
    const primary = document.getElementById('webGroupIdSelect')?.value || 'DISC-WEB-01';
    const second = document.getElementById('webSecondChoiceGroupSelect')?.value || 'DISC-LR6-SEC-OPEN';
    const headers = getWebAuthHeaders();
    headers['Idempotency-Key'] = generateWebIdempotencyKey();
    const res = await fetch(`${getApiBase()}/v1/second-choices`, {
        method: 'POST',
        headers,
        body: JSON.stringify({ primary_group_id: primary, second_choice_group_id: second })
    });
    const body = await res.json().catch(() => ({}));
    appendWebOpLog(`[POST /v1/second-choices -> HTTP ${res.status}] ${JSON.stringify(body)}`);
    await loadSecondChoices();
}

export async function loadSecondChoices() {
    if (!appState.webAccessToken) {
        const tbody = document.getElementById('secondChoicesTableBody');
        if (tbody) tbody.innerHTML = '';
        return;
    }
    const res = await fetch(`${getApiBase()}/v1/second-choices`, { headers: getWebAuthHeaders() });
    if (!res.ok) return;
    const data = await res.json().catch(() => ({}));
    const tbody = document.getElementById('secondChoicesTableBody');
    if (!tbody) return;
    tbody.innerHTML = '';

    for (const sc of (data.items || [])) {
        const tr = document.createElement('tr');

        const tdPrim = document.createElement('td');
        const stPrim = document.createElement('strong');
        stPrim.textContent = sc.primary_group_id;
        tdPrim.appendChild(stPrim);
        tr.appendChild(tdPrim);

        const tdSec = document.createElement('td');
        const stSec = document.createElement('strong');
        stSec.textContent = sc.second_choice_group_id;
        tdSec.appendChild(stSec);
        tr.appendChild(tdSec);

        const tdSt = document.createElement('td');
        const spSt = document.createElement('span');
        spSt.className = 'badge badge-ok';
        spSt.textContent = sc.status;
        tdSt.appendChild(spSt);
        tr.appendChild(tdSt);

        const tdMeta = document.createElement('td');
        tdMeta.style.fontSize = '11px';
        tdMeta.textContent = sc.assigned_by_owner
            ? `${sc.assigned_by_owner} (gen=${sc.assigned_generation})`
            : (sc.primary_failure_code || '—');
        tr.appendChild(tdMeta);

        const tdAct = document.createElement('td');
        if (sc.status === 'pending' || sc.status === 'standby_primary_held') {
            const btnCancel = document.createElement('button');
            btnCancel.className = 'secondary';
            btnCancel.textContent = 'Скасувати';
            btnCancel.addEventListener('click', () => cancelSecondChoice(sc.id));
            tdAct.appendChild(btnCancel);
        } else {
            tdAct.textContent = '—';
        }
        tr.appendChild(tdAct);
        tbody.appendChild(tr);
    }
}

export async function cancelSecondChoice(id) {
    const res = await fetch(`${getApiBase()}/v1/second-choices/${encodeURIComponent(id)}/cancel`, {
        method: 'POST',
        headers: getWebAuthHeaders()
    });
    appendWebOpLog(`[POST /v1/second-choices/${id}/cancel -> HTTP ${res.status}]`);
    await loadSecondChoices();
}
