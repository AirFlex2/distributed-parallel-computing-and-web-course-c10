-- =============================================================================
-- Міграція 014: Web ЛР4 (О4.1–О4.4) та РПО ЛР4 (О4.2–О4.5)
-- Таблиці асинхронних операцій, Transactional Outbox, дедуплікації worker,
-- сповіщень користувачів у PostgreSQL та журналу пакетних звітів Apache Spark.
-- =============================================================================

-- Поділ каналу виконання заявок на запис у відомість:
--   - 'dpc_queue': автономна черга РПО ЛР1–ЛР3 (Ray / local) та порівняльний режим;
--   - 'kafka_outbox': спільна асинхронна операція Web+РПО ЛР4 (Outbox -> Kafka -> worker -> external-sim).
ALTER TABLE enrollment_requests
    ADD COLUMN IF NOT EXISTS execution_channel TEXT NOT NULL DEFAULT 'dpc_queue';

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'chk_enrollment_requests_execution_channel'
    ) THEN
        ALTER TABLE enrollment_requests
            ADD CONSTRAINT chk_enrollment_requests_execution_channel
            CHECK (execution_channel IN ('dpc_queue', 'kafka_outbox'));
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS idx_enrollment_requests_status_channel
    ON enrollment_requests(status, execution_channel);

-- О4.1 Web: Довготривалі асинхронні операції
CREATE TABLE IF NOT EXISTS operations (
    id UUID PRIMARY KEY,
    user_id TEXT NOT NULL,
    student_id TEXT NOT NULL REFERENCES student(id) ON DELETE CASCADE,
    enrollment_id UUID NOT NULL REFERENCES enrollment(id) ON DELETE CASCADE,
    request_id UUID NOT NULL REFERENCES enrollment_requests(id) ON DELETE CASCADE,
    operation_type TEXT NOT NULL DEFAULT 'enrollment.registration',
    status TEXT NOT NULL CHECK (status IN ('pending', 'running', 'succeeded', 'failed')),
    version INT NOT NULL DEFAULT 1 CHECK (version >= 1),
    idempotency_key TEXT NULL,
    request_payload_hash TEXT NULL,
    effect_id TEXT NULL,
    result_json TEXT NULL,
    error_code TEXT NULL,
    error_reason TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    started_at TIMESTAMPTZ NULL,
    finished_at TIMESTAMPTZ NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_operations_idempotency_key
    ON operations(idempotency_key)
    WHERE idempotency_key IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS uq_operations_active_enrollment
    ON operations(enrollment_id)
    WHERE status IN ('pending', 'running');

CREATE INDEX IF NOT EXISTS idx_operations_user_id
    ON operations(user_id, created_at DESC);

-- О4.2 Web: Transactional Outbox для доменних подій С10 (Kafka topic domain-events)
CREATE TABLE IF NOT EXISTS outbox_events (
    seq_id BIGSERIAL UNIQUE,
    event_id UUID PRIMARY KEY,
    event_type TEXT NOT NULL,
    entity_type TEXT NOT NULL,
    entity_id TEXT NOT NULL,
    entity_version INT NOT NULL,
    occurred_at TIMESTAMPTZ NOT NULL,
    payload JSONB NOT NULL,
    published_at TIMESTAMPTZ NULL,
    publish_attempts INT NOT NULL DEFAULT 0,
    last_error TEXT NULL
);

CREATE INDEX IF NOT EXISTS idx_outbox_events_unpublished
    ON outbox_events(occurred_at ASC, seq_id ASC)
    WHERE published_at IS NULL;

-- О4.3 Web: Журнал оброблених повідомлень споживача (handler_id, event_id)
CREATE TABLE IF NOT EXISTS processed_messages (
    handler_id TEXT NOT NULL,
    event_id UUID NOT NULL,
    processed_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (handler_id, event_id)
);

-- О4.1, О4.3 Web: Сповіщення користувачів за підсумком операції (унікальність на повторах)
CREATE TABLE IF NOT EXISTS notifications (
    id BIGSERIAL PRIMARY KEY,
    user_id TEXT NOT NULL,
    student_id TEXT NOT NULL REFERENCES student(id) ON DELETE CASCADE,
    enrollment_id UUID NULL REFERENCES enrollment(id) ON DELETE CASCADE,
    operation_id UUID NULL REFERENCES operations(id) ON DELETE CASCADE,
    kind TEXT NOT NULL,
    title TEXT NOT NULL,
    message TEXT NOT NULL,
    payload JSONB NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_notifications_operation_kind
    ON notifications(operation_id, kind)
    WHERE operation_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS idx_notifications_user_created
    ON notifications(user_id, created_at DESC);

-- О4.2–О4.5 РПО: Узгоджений стан запусків та результатів пакетного звіту Apache Spark
CREATE TABLE IF NOT EXISTS spark_report_runs (
    run_id TEXT PRIMARY KEY,
    spark_job_id TEXT NULL,
    dataset TEXT NOT NULL,
    mode TEXT NOT NULL CHECK (mode IN ('baseline', 'salting')),
    partitions INT NOT NULL,
    salt_buckets INT NOT NULL DEFAULT 8,
    state TEXT NOT NULL CHECK (state IN ('running', 'done', 'failed')),
    started_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    finished_at TIMESTAMPTZ NULL,
    duration_ms DOUBLE PRECISION NULL,
    error_message TEXT NULL,
    plan_text TEXT NULL,
    stage_metrics_json JSONB NULL,
    result_json JSONB NULL
);

CREATE INDEX IF NOT EXISTS idx_spark_report_runs_started
    ON spark_report_runs(started_at DESC);
