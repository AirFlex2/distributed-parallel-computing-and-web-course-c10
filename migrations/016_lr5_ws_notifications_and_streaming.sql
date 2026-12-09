-- =============================================================================
-- Міграція 016: Web ЛР5 (О5.1–О5.4) та РПО ЛР5 (О5.1–О5.5)
-- Сумісна зворотна розширююча міграція (safe for v1-lr4):
--   - ws_tickets: одноразові 30-секундні квитки WebSocket (SHA-256 хеш, атомарне споживання)
--   - user_notification_counters + trigger: безпропускні монотонні позиції за порядком COMMIT
--   - group_notification_subscriptions: авторизовані підписники на відкриття / залишок місць
--   - outbox_events.topic / partition_key: маршрутизація (domain-events, notifications, enrollments)
--   - stream_enrollment_windows: ідемпотентна таблиця фіналізованих вікон Spark Structured Streaming
-- =============================================================================

CREATE TABLE IF NOT EXISTS ws_tickets (
    ticket_hash TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES web_users(id) ON DELETE CASCADE,
    session_token_hash TEXT NOT NULL REFERENCES web_auth_tokens(token_hash) ON DELETE CASCADE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at TIMESTAMPTZ NOT NULL,
    consumed_at TIMESTAMPTZ NULL,
    consumed_by_instance TEXT NULL
);

CREATE INDEX IF NOT EXISTS idx_ws_tickets_user_id ON ws_tickets(user_id);
CREATE INDEX IF NOT EXISTS idx_ws_tickets_expires_at ON ws_tickets(expires_at);

CREATE TABLE IF NOT EXISTS user_notification_counters (
    user_id TEXT PRIMARY KEY,
    last_position BIGINT NOT NULL DEFAULT 0 CHECK (last_position >= 0)
);

CREATE TABLE IF NOT EXISTS group_notification_subscriptions (
    user_id TEXT NOT NULL REFERENCES web_users(id) ON DELETE CASCADE,
    group_id TEXT NOT NULL REFERENCES discipline_group(id) ON DELETE CASCADE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, group_id)
);

-- Сумісне розширення notifications без порушення старих вставок з v1-lr4
ALTER TABLE notifications
    ALTER COLUMN student_id DROP NOT NULL;

ALTER TABLE notifications
    ADD COLUMN IF NOT EXISTS position BIGINT;

ALTER TABLE notifications
    ADD COLUMN IF NOT EXISTS dedup_key TEXT NULL;

-- Бекфіл позицій для існуючих сповіщень (в межах транзакції, відсортовано за created_at, id)
WITH ranked AS (
    SELECT id,
           user_id,
           ROW_NUMBER() OVER (PARTITION BY user_id ORDER BY created_at ASC, id ASC)::BIGINT AS pos
    FROM notifications
)
UPDATE notifications n
SET position = r.pos
FROM ranked r
WHERE n.id = r.id
  AND n.position IS NULL;

INSERT INTO user_notification_counters (user_id, last_position)
SELECT user_id, COALESCE(MAX(position), 0)
FROM notifications
GROUP BY user_id
ON CONFLICT (user_id) DO UPDATE SET
    last_position = GREATEST(user_notification_counters.last_position, EXCLUDED.last_position);

CREATE OR REPLACE FUNCTION fn_assign_notification_position()
RETURNS TRIGGER AS $$
DECLARE
    next_pos BIGINT;
BEGIN
    IF NEW.operation_id IS NOT NULL AND EXISTS (
        SELECT 1 FROM notifications
        WHERE operation_id = NEW.operation_id AND kind = NEW.kind
    ) THEN
        RETURN NULL;
    END IF;

    IF NEW.dedup_key IS NOT NULL AND EXISTS (
        SELECT 1 FROM notifications
        WHERE user_id = NEW.user_id AND dedup_key = NEW.dedup_key
    ) THEN
        RETURN NULL;
    END IF;

    IF NEW.position IS NULL OR NEW.position <= 0 THEN
        INSERT INTO user_notification_counters (user_id, last_position)
        VALUES (NEW.user_id, 1)
        ON CONFLICT (user_id) DO UPDATE
            SET last_position = user_notification_counters.last_position + 1
        RETURNING last_position INTO next_pos;

        NEW.position := next_pos;
    ELSE
        INSERT INTO user_notification_counters (user_id, last_position)
        VALUES (NEW.user_id, NEW.position)
        ON CONFLICT (user_id) DO UPDATE
            SET last_position = GREATEST(user_notification_counters.last_position, EXCLUDED.last_position);
    END IF;

    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_assign_notification_position ON notifications;
CREATE TRIGGER trg_assign_notification_position
BEFORE INSERT ON notifications
FOR EACH ROW
EXECUTE FUNCTION fn_assign_notification_position();

ALTER TABLE notifications
    ALTER COLUMN position SET NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS uq_notifications_user_position
    ON notifications(user_id, position);

CREATE INDEX IF NOT EXISTS idx_notifications_user_position_asc
    ON notifications(user_id, position ASC);

CREATE UNIQUE INDEX IF NOT EXISTS uq_notifications_user_dedup
    ON notifications(user_id, dedup_key)
    WHERE dedup_key IS NOT NULL;

-- Сумісне розширення outbox_events для маршрутизації в notifications / enrollments
ALTER TABLE outbox_events
    ADD COLUMN IF NOT EXISTS topic TEXT NOT NULL DEFAULT 'domain-events';

ALTER TABLE outbox_events
    ADD COLUMN IF NOT EXISTS partition_key TEXT NULL;

CREATE INDEX IF NOT EXISTS idx_outbox_events_topic_unpublished
    ON outbox_events(topic, occurred_at ASC, seq_id ASC)
    WHERE published_at IS NULL;

-- Таблиця фіналізованих вікон потокової аналітики Spark Structured Streaming (РПО ЛР5 О5.2–О5.5)
CREATE TABLE IF NOT EXISTS stream_enrollment_windows (
    stream_key TEXT NOT NULL DEFAULT 'default',
    discipline_id TEXT NOT NULL,
    window_start TIMESTAMPTZ NOT NULL,
    window_end TIMESTAMPTZ NOT NULL,
    count BIGINT NOT NULL CHECK (count >= 0),
    batch_id BIGINT NOT NULL DEFAULT 0,
    written_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (stream_key, discipline_id, window_start, window_end)
);

CREATE INDEX IF NOT EXISTS idx_stream_enrollment_windows_default_order
    ON stream_enrollment_windows(stream_key, window_start ASC, window_end ASC, discipline_id ASC);
