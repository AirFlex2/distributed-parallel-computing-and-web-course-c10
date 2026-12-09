import {
    escapeHtml,
    getApiBase,
    appendLog,
    appendWebOpLog,
    refreshAll
} from './state.js';
import { getDpcAuthHeaders } from './http.js';

export async function loadGroups() {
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
            const badgeText = invHolds ? `Дотримано (${taken} <= ${seats})` : `ПОРУШЕНО (${taken} > ${seats})`;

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

export async function loadMetrics() {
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

export async function submitSingleEnrollment() {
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

export async function resetEnvironment(unsafeMode) {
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
