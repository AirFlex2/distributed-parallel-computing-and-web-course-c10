import test from 'node:test';
import assert from 'node:assert/strict';
import { createNotificationEngine } from '../../client/modules/notifications.js';

function makeNotification(pos, kind = 'registration.succeeded') {
    return {
        position: pos,
        kind,
        title: `Title #${pos}`,
        message: `Message #${pos}`,
        payload: { seq: pos },
        created_at: '2026-12-09T01:00:00Z'
    };
}

test('O5.3: position 12 before 11 does NOT advance cursor; transient 503 keeps cursor at 10; recovery applies 11 then 12 in order', async () => {
    const appliedOrder = [];
    const cursorHistory = [];
    const errors = [];
    let historyFail503 = true;

    const dbItems = [];
    for (let p = 1; p <= 12; p++) dbItems.push(makeNotification(p));

    let retryCallback = null;
    const engine = createNotificationEngine({
        fetchHead: async () => 12,
        fetchAfter: async (after, limit) => {
            if (historyFail503) {
                throw new Error('HTTP 503 Service Unavailable при читанні /v1/me/notifications');
            }
            return dbItems.filter(x => x.position > after).slice(0, limit);
        },
        onApply: (item) => appliedOrder.push(item.position),
        onCursorChange: (pos) => cursorHistory.push(pos),
        onError: (err) => errors.push(err.message),
        scheduleRetry: (fn) => { retryCallback = fn; }
    });

    engine.resetForUser('user-a', 10);

    // 1. Позиція 12 надходить раніше 11, API повертає 503 при дочитуванні 11
    const res12 = await engine.handleIncomingFrame(makeNotification(12));
    assert.equal(res12.ok, false);
    assert.equal(engine.getState().lastAppliedPos, 10);
    assert.deepEqual(engine.getState().bufferedPositions, [12]);
    assert.deepEqual(appliedOrder, []);
    assert.equal(errors.length, 1);
    assert.ok(retryCallback !== null);

    // 2. API відновлюється -> повторна синхронізація застосовує 11 та 12 строго по порядку
    historyFail503 = false;
    await engine.syncToHead();
    assert.equal(engine.getState().lastAppliedPos, 12);
    assert.deepEqual(engine.getState().bufferedPositions, []);
    assert.deepEqual(appliedOrder, [11, 12]);
    assert.deepEqual(cursorHistory, [11, 12]);
});

test('O5.3: malformed JSON or invalid items shape never advances cursor or clears needsSync', async () => {
    const applied = [];
    const engine = createNotificationEngine({
        fetchHead: async () => 5,
        fetchAfter: async () => {
            throw new SyntaxError('Unexpected token < in JSON at position 0');
        },
        onApply: (item) => applied.push(item.position),
        scheduleRetry: () => {}
    });

    engine.resetForUser('user-a', 2);
    const res = await engine.syncToHead();
    assert.equal(res.ok, false);
    assert.equal(engine.getState().lastAppliedPos, 2);
    assert.equal(engine.getState().needsSync, true);
    assert.deepEqual(applied, []);
});

test('O5.3: concurrent WebSocket frames serialize strictly without racing or skipping cursor', async () => {
    const applied = [];
    const items = Array.from({ length: 6 }, (_, idx) => makeNotification(idx + 1));

    const engine = createNotificationEngine({
        fetchHead: async () => 10,
        fetchAfter: async (after, limit) => {
            await new Promise(r => setTimeout(r, 15));
            return items.filter(x => x.position > after).slice(0, limit);
        },
        onApply: (item) => applied.push(item.position),
        scheduleRetry: () => {}
    });

    engine.resetForUser('user-a', 0);

    // Одночасно надходить пачка позачергових та дубльованих кадрів
    await Promise.all([
        engine.handleIncomingFrame(makeNotification(4)),
        engine.handleIncomingFrame(makeNotification(2)),
        engine.handleIncomingFrame(makeNotification(1)),
        engine.handleIncomingFrame(makeNotification(2)),
        engine.handleIncomingFrame(makeNotification(6)),
        engine.handleIncomingFrame(makeNotification(3)),
        engine.handleIncomingFrame(makeNotification(5))
    ]);

    assert.equal(engine.getState().lastAppliedPos, 6);
    assert.deepEqual(applied, [1, 2, 3, 4, 5, 6]);
    assert.deepEqual(engine.getState().bufferedPositions, []);
});

test('O5.3: history larger than 1000 notifications (>20 pages of 50) recovers completely without arbitrary cap', async () => {
    const total = 1055;
    const allItems = Array.from({ length: total }, (_, idx) => makeNotification(idx + 1));
    let pagesFetched = 0;

    const engine = createNotificationEngine({
        fetchHead: async () => total,
        fetchAfter: async (after, limit) => {
            pagesFetched++;
            return allItems.filter(x => x.position > after).slice(0, limit);
        },
        pageLimit: 50,
        scheduleRetry: () => {}
    });

    engine.resetForUser('user-bulk', 0);
    const res = await engine.syncToHead();

    assert.equal(res.ok, true);
    assert.equal(engine.getState().lastAppliedPos, total);
    assert.equal(engine.getState().appliedItems.length, total);
    assert.ok(pagesFetched >= 22);
    assert.equal(engine.getState().needsSync, false);
});

test('O5.3: user switch (logout A -> login B) isolates cursors, clears buffer, and discards stale async A response', async () => {
    const appliedA = [];
    const appliedB = [];
    let currentOwner = 'A';

    let releaseUserAFetch;
    const userAFetchGate = new Promise(r => { releaseUserAFetch = r; });

    const engine = createNotificationEngine({
        fetchHead: async () => (currentOwner === 'A' ? 5 : 2),
        fetchAfter: async (after) => {
            if (currentOwner === 'A') {
                await userAFetchGate;
                return [makeNotification(4), makeNotification(5)];
            }
            return [makeNotification(1, 'user.b'), makeNotification(2, 'user.b')].filter(x => x.position > after);
        },
        onApply: (item) => {
            if (engine.getState().userId === 'user-a') appliedA.push(item.position);
            else appliedB.push(`${item.kind}#${item.position}`);
        },
        scheduleRetry: () => {}
    });

    // 1. User A запускає повільний sync з позиції 3 -> в цей час приходить перемикання на User B
    engine.resetForUser('user-a', 3);
    const slowSyncA = engine.syncToHead();

    await new Promise(r => setTimeout(r, 10));

    // User A виходить і входить User B зі своїм курсором 0
    currentOwner = 'B';
    engine.resetForUser('user-b', 0);
    assert.equal(engine.getState().lastAppliedPos, 0);
    assert.deepEqual(engine.getState().appliedItems, []);

    // Відпускаємо старий HTTP-запит User A
    releaseUserAFetch();
    const resA = await slowSyncA;
    assert.equal(resA.stale, true);
    assert.deepEqual(appliedA, []);

    // User B синхронізує власну стрічку без змішування з A
    const resB = await engine.syncToHead();
    assert.equal(resB.ok, true);
    assert.equal(engine.getState().lastAppliedPos, 2);
    assert.deepEqual(appliedB, ['user.b#1', 'user.b#2']);
});

test('O5.3: reconnect recovery catches up gaps arrived during disconnect + buffers concurrent live frames', async () => {
    const db = [makeNotification(1), makeNotification(2), makeNotification(3), makeNotification(4)];
    const applied = [];

    const engine = createNotificationEngine({
        fetchHead: async () => 4,
        fetchAfter: async (after, limit) => db.filter(x => x.position > after).slice(0, limit),
        onApply: (item) => applied.push(item.position),
        scheduleRetry: () => {}
    });

    // Було 1, потім розрив (пропущені 2,3,4), при перепідключенні прийшов live кадр 5 ще до завершення catch-up
    engine.resetForUser('user-reconnect', 1);
    await Promise.all([
        engine.syncToHead(),
        engine.handleIncomingFrame(makeNotification(5))
    ]);

    assert.equal(engine.getState().lastAppliedPos, 5);
    assert.deepEqual(applied, [2, 3, 4, 5]);
    assert.equal(engine.getState().needsSync, false);
});

test('O5.3: handleServerReset clears cursor/buffer and applies fresh #1, #2 notifications cleanly', async () => {
    let db = [makeNotification(1), makeNotification(2)];
    let resetCalls = 0;
    const applied = [];

    const engine = createNotificationEngine({
        fetchHead: async () => db.length,
        fetchAfter: async (after, limit) => db.filter(x => x.position > after).slice(0, limit),
        onApply: (item) => applied.push(item.position),
        onReset: () => { resetCalls++; applied.length = 0; },
        scheduleRetry: () => {}
    });

    engine.resetForUser('student-1', 15);
    resetCalls = 0;

    const resetRes = await engine.handleServerReset('admin_reset');
    assert.equal(resetRes.ok, true);
    assert.equal(resetRes.cursor, 0);
    assert.equal(resetCalls, 1);
    assert.equal(engine.getState().lastAppliedPos, 0);
    assert.equal(engine.getState().needsSync, false);

    const f1 = await engine.handleIncomingFrame(makeNotification(1));
    const f2 = await engine.handleIncomingFrame(makeNotification(2));
    assert.equal(f1.ok, true);
    assert.equal(f2.ok, true);
    assert.equal(engine.getState().lastAppliedPos, 2);
    assert.deepEqual(applied, [1, 2]);
});

test('O5.3: syncToHead rewinds persisted cursor when server head < lastAppliedPos after admin reset', async () => {
    const db = [makeNotification(1), makeNotification(2), makeNotification(3)];
    const applied = [];

    const engine = createNotificationEngine({
        fetchHead: async () => 3,
        fetchAfter: async (after, limit) => db.filter(x => x.position > after).slice(0, limit),
        onApply: (item) => applied.push(item.position),
        onReset: () => { applied.length = 0; },
        scheduleRetry: () => {}
    });

    // Клієнт пам'ятав стару позицію 22 з попередньої сесії до /v1/admin/reset
    engine.resetForUser('student-1', 22);
    const syncRes = await engine.syncToHead();

    assert.equal(syncRes.ok, true);
    assert.equal(engine.getState().lastAppliedPos, 3);
    assert.deepEqual(applied, [1, 2, 3]);
    assert.equal(engine.getState().needsSync, false);
});
