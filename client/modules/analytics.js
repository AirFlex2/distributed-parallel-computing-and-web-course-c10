import { getApiBase } from './state.js';
import { getDpcAuthHeaders } from './http.js';

export async function refreshStreamVsBatch() {
    const logBox = document.getElementById('dpcLr5Lr6Log');
    const [pRes, bRes] = await Promise.all([
        fetch(`${getApiBase()}/v1/panel`, { headers: getDpcAuthHeaders() }),
        fetch(`${getApiBase()}/v1/panel/batch?watermark_seconds=60`, { headers: getDpcAuthHeaders() })
    ]);
    const pData = await pRes.json().catch(() => ({}));
    const bData = await bRes.json().catch(() => ({}));

    const mapP = new Map((pData.windows || []).map(w => [`${w.discipline_id}|${w.window_start}|${w.window_end}`, w.count]));
    const mapB = new Map((bData.windows || []).map(w => [`${w.discipline_id}|${w.window_start}|${w.window_end}`, w.count]));
    let diffs = 0;
    for (const k of new Set([...mapP.keys(), ...mapB.keys()])) {
        if (mapP.get(k) !== mapB.get(k)) diffs++;
    }

    if (logBox) {
        logBox.textContent =
            `[РПО ЛР5 О5.2/О5.5] /v1/panel (${mapP.size} вікон) vs /v1/panel/batch (${mapB.size} вікон): розбіжностей = ${diffs}\n` +
            JSON.stringify((pData.windows || []).slice(0, 12), null, 2);
    }
}

export async function refreshCoordinatorAndHistory() {
    const logBox = document.getElementById('dpcLr5Lr6Log');
    const [cRes, hRes, chkRes] = await Promise.all([
        fetch(`${getApiBase()}/v1/coordinator`, { headers: getDpcAuthHeaders() }),
        fetch(`${getApiBase()}/v1/history?limit=25`, { headers: getDpcAuthHeaders() }),
        fetch(`${getApiBase()}/v1/history/check`, { headers: getDpcAuthHeaders() })
    ]);
    const cData = await cRes.json().catch(() => ({}));
    const hData = await hRes.json().catch(() => ({}));
    const chkData = await chkRes.json().catch(() => ({}));

    const ownerBadge = document.getElementById('dpcCoordOwnerBadge');
    if (ownerBadge) {
        ownerBadge.className = `badge ${cData.owner ? 'badge-ok' : 'badge-warn'}`;
        ownerBadge.textContent = cData.owner ? `${cData.owner} (gen=${cData.generation})` : 'Координатор: відсутній';
    }
    const histBadge = document.getElementById('dpcHistoryOkBadge');
    if (histBadge) {
        histBadge.className = `badge ${chkData.ok ? 'badge-ok' : 'badge-err'}`;
        histBadge.textContent = `History ok=${chkData.ok} (подій=${chkData.checked_events ?? 0})`;
    }
    if (logBox) {
        logBox.textContent = JSON.stringify({ coordinator: cData, history_check: chkData, recent_history: (hData.items || []).slice(-10) }, null, 2);
    }
}
