-- =============================================================================
-- Міграція 018: Виправлення конкурентної гонки позицій notifications (Web О5.3)
-- та розширення ізольованої пісочниці fencing для двокоординаторного досліду (РПО О6.3).
-- Повністю зворотньо сумісна з v1-lr4 (не перенумеровує існуючі рядки).
-- =============================================================================

CREATE OR REPLACE FUNCTION fn_assign_notification_position()
RETURNS TRIGGER AS $$
DECLARE
    next_pos BIGINT;
BEGIN
    -- 1. Спочатку гарантуємо наявність рядка лічильника і блокуємо його FOR UPDATE для user_id.
    -- Це серіалізує одночасні INSERT/дедуплікаційні перевірки цього користувача
    -- і гарантує, що дубль не збільшить last_position та не створить пропуск (gap).
    INSERT INTO user_notification_counters (user_id, last_position)
    VALUES (NEW.user_id, 0)
    ON CONFLICT (user_id) DO NOTHING;

    PERFORM 1
    FROM user_notification_counters
    WHERE user_id = NEW.user_id
    FOR UPDATE;

    -- 2. Перевірки дедуплікації виконуються ПІСЛЯ захоплення блокування user_notification_counters.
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

    -- 3. Інкрементуємо лічильник тільки для дійсно нового сповіщення.
    IF NEW.position IS NULL OR NEW.position <= 0 THEN
        UPDATE user_notification_counters
        SET last_position = last_position + 1
        WHERE user_id = NEW.user_id
        RETURNING last_position INTO next_pos;

        NEW.position := next_pos;
    ELSE
        UPDATE user_notification_counters
        SET last_position = GREATEST(last_position, NEW.position)
        WHERE user_id = NEW.user_id;
    END IF;

    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

-- Ізольовані наміри пісочниці для реального двокоординаторного досліду РПО О6.3 (ALLOW_TEST_OVERRIDES=true)
CREATE TABLE IF NOT EXISTS unsafe_fencing_sandbox_intents (
    id UUID PRIMARY KEY,
    request_id UUID NOT NULL,
    student_id TEXT NOT NULL,
    target_group_id TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'assigned')),
    assigned_by_owner TEXT NULL,
    assigned_generation BIGINT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
