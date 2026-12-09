-- =============================================================================
-- Міграція 017: Web ЛР6 (О6.1–О6.4) та РПО ЛР6 (О6.1–О6.3)
-- Expand-міграція: повністю сумісна з попередньою версією v1-lr4 (не змінює обов'язкові поля,
-- не видаляє жодних існуючих колонок чи даних).
--   - second_choice_intents: намір другого вибору без подвійного резервування у Web
--   - coordinator_state / coordinator_history: захист ресурсу поколінням (fencing) та аудит
--   - unsafe_fencing_sandbox_*: суворо ізольовані таблиці для досліду О6.3 без fencing
--   - демодані ЛР5/ЛР6 з is_test_only = TRUE (не заважають існуючим тестам ЛР1–ЛР4)
-- =============================================================================

CREATE TABLE IF NOT EXISTS second_choice_intents (
    id UUID PRIMARY KEY,
    request_id UUID NOT NULL UNIQUE,
    user_id TEXT NOT NULL REFERENCES web_users(id) ON DELETE CASCADE,
    student_id TEXT NOT NULL REFERENCES student(id) ON DELETE CASCADE,
    primary_group_id TEXT NOT NULL REFERENCES discipline_group(id) ON DELETE CASCADE,
    primary_discipline_id TEXT NOT NULL REFERENCES discipline(id) ON DELETE CASCADE,
    primary_enrollment_id UUID NULL REFERENCES enrollment(id) ON DELETE SET NULL,
    primary_failure_code TEXT NULL,
    second_group_id TEXT NOT NULL REFERENCES discipline_group(id) ON DELETE CASCADE,
    second_discipline_id TEXT NOT NULL REFERENCES discipline(id) ON DELETE CASCADE,
    status TEXT NOT NULL CHECK (status IN (
        'standby_primary_held',
        'pending',
        'assigned',
        'skipped_primary_obtained',
        'rejected',
        'cancelled'
    )),
    idempotency_key TEXT NULL,
    request_payload_hash TEXT NULL,
    assigned_enrollment_id UUID NULL REFERENCES enrollment(id) ON DELETE SET NULL,
    assigned_by_owner TEXT NULL,
    assigned_generation BIGINT NULL,
    rejection_reason TEXT NULL,
    is_isolated_unsafe_test BOOLEAN NOT NULL DEFAULT FALSE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT chk_second_choice_distinct_discipline CHECK (primary_discipline_id <> second_discipline_id)
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_second_choice_student_idem
    ON second_choice_intents(student_id, idempotency_key)
    WHERE idempotency_key IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS uq_second_choice_active_discipline
    ON second_choice_intents(student_id, second_discipline_id)
    WHERE status IN ('standby_primary_held', 'pending', 'assigned')
      AND is_isolated_unsafe_test = FALSE;

CREATE INDEX IF NOT EXISTS idx_second_choice_intents_status
    ON second_choice_intents(status, created_at ASC);

CREATE INDEX IF NOT EXISTS idx_second_choice_intents_primary_enr
    ON second_choice_intents(primary_enrollment_id)
    WHERE primary_enrollment_id IS NOT NULL;

-- Зареєстроване поточне покоління координатора РПО для ролі (РПО ЛР6 О6.2)
CREATE TABLE IF NOT EXISTS coordinator_state (
    role TEXT PRIMARY KEY,
    owner TEXT NOT NULL,
    generation BIGINT NOT NULL CHECK (generation > 0),
    registered_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Транзакційно впорядкована історія реєстрацій поколінь та операцій розподілу (РПО ЛР6 О6.2–О6.3)
CREATE TABLE IF NOT EXISTS coordinator_history (
    seq BIGSERIAL PRIMARY KEY,
    event_kind TEXT NOT NULL CHECK (event_kind IN (
        'generation_registered',
        'generation_rejected',
        'assign_accepted',
        'assign_rejected'
    )),
    role TEXT NOT NULL,
    owner TEXT NOT NULL,
    generation BIGINT NOT NULL,
    current_registered_generation BIGINT NULL,
    fencing_enabled BOOLEAN NOT NULL DEFAULT TRUE,
    intent_id UUID NULL,
    request_id UUID NULL,
    student_id TEXT NULL,
    target_group_id TEXT NULL,
    assigned_enrollment_id UUID NULL,
    accepted BOOLEAN NOT NULL,
    reason TEXT NULL,
    is_isolated_test BOOLEAN NOT NULL DEFAULT FALSE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_coordinator_history_role_seq
    ON coordinator_history(role, is_isolated_test, seq ASC);

-- Суворо ізольована пісочниця виключно для демонстрації порушення інваріанту при FENCING=off (О6.3)
CREATE TABLE IF NOT EXISTS unsafe_fencing_sandbox_groups (
    group_id TEXT PRIMARY KEY,
    seats INT NOT NULL,
    available INT NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS unsafe_fencing_sandbox_assignments (
    id BIGSERIAL PRIMARY KEY,
    request_id UUID NOT NULL,
    student_id TEXT NOT NULL,
    group_id TEXT NOT NULL,
    owner TEXT NOT NULL,
    generation BIGINT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Виділені тестові дисципліни та групи для ЛР5/ЛР6 (is_test_only = TRUE, dpc_sandbox_enabled = FALSE)
INSERT INTO discipline (id, code, title, ects, is_test_only) VALUES
    ('DISC-LR5-LOW', 'CS-LR5-LOW', 'Тестова дисципліна сповіщень ЛР5 (низький залишок)', 4.0, TRUE),
    ('DISC-LR6-P1', 'CS-LR6-P1', 'Хмарні обчислення (перший вибір ЛР6, 1 місце)', 4.0, TRUE),
    ('DISC-LR6-S1', 'CS-LR6-S1', 'Реактивні мікросервіси (другий вибір ЛР6)', 4.0, TRUE),
    ('DISC-LR6-P2', 'CS-LR6-P2', 'Аналітика потоків даних (перший вибір ЛР6 відкритий)', 5.0, TRUE),
    ('DISC-LR6-S2', 'CS-LR6-S2', 'Координація розподілених систем (другий вибір 2 місця)', 5.0, TRUE)
ON CONFLICT (id) DO NOTHING;

INSERT INTO discipline_group (
    id, discipline_id, group_code, seats, available,
    opens_at, closes_at, university_tz, closed, dpc_sandbox_enabled
) VALUES
    ('DISC-LR5-LOWSEATS', 'DISC-LR5-LOW', 'LR5-LOW-G1', 3, 3, '2025-01-01T08:00:00Z', '2027-12-31T20:00:00Z', 'Europe/Kyiv', FALSE, FALSE),
    ('DISC-LR6-PRIM-FULL', 'DISC-LR6-P1', 'LR6-PRIM-G1', 1, 1, '2025-01-01T08:00:00Z', '2027-12-31T20:00:00Z', 'Europe/Kyiv', FALSE, FALSE),
    ('DISC-LR6-SEC-OPEN', 'DISC-LR6-S1', 'LR6-SEC-G1', 10, 10, '2025-01-01T08:00:00Z', '2027-12-31T20:00:00Z', 'Europe/Kyiv', FALSE, FALSE),
    ('DISC-LR6-PRIM-OPEN', 'DISC-LR6-P2', 'LR6-PRIM-G2', 10, 10, '2025-01-01T08:00:00Z', '2027-12-31T20:00:00Z', 'Europe/Kyiv', FALSE, FALSE),
    ('DISC-LR6-SEC-TWO', 'DISC-LR6-S2', 'LR6-SEC-G2', 2, 2, '2025-01-01T08:00:00Z', '2027-12-31T20:00:00Z', 'Europe/Kyiv', FALSE, FALSE)
ON CONFLICT (id) DO NOTHING;

INSERT INTO student (id, email, full_name, max_disciplines, active_count, active_ects)
SELECT
    'student-lr5-' || i::text,
    'lr5.' || i::text || '@test.inf.ua',
    'Студент ЛР5 №' || i::text,
    5, 0, 0.0
FROM generate_series(1, 5) AS i
ON CONFLICT (id) DO NOTHING;

INSERT INTO student (id, email, full_name, max_disciplines, active_count, active_ects)
SELECT
    'student-lr6-' || i::text,
    'lr6.' || i::text || '@test.inf.ua',
    'Студент ЛР6 №' || i::text,
    5, 0, 0.0
FROM generate_series(1, 10) AS i
ON CONFLICT (id) DO NOTHING;
