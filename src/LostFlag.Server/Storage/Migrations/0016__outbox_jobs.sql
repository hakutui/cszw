CREATE TABLE IF NOT EXISTS outbox_jobs (
    job_id UUID PRIMARY KEY,
    job_key TEXT NOT NULL UNIQUE
        CHECK (length(btrim(job_key)) BETWEEN 1 AND 240),
    job_type TEXT NOT NULL
        CHECK (length(btrim(job_type)) BETWEEN 1 AND 160),
    aggregate_type TEXT NOT NULL
        CHECK (length(btrim(aggregate_type)) BETWEEN 1 AND 120),
    aggregate_id TEXT NOT NULL
        CHECK (length(btrim(aggregate_id)) BETWEEN 1 AND 200),
    payload JSONB NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
    job_state INTEGER NOT NULL DEFAULT 10
        CHECK (job_state IN (10, 20, 30, 40)),
    available_at TIMESTAMPTZ NOT NULL,
    attempt_count INTEGER NOT NULL DEFAULT 0
        CHECK (attempt_count >= 0),
    max_attempts INTEGER NOT NULL
        CHECK (max_attempts BETWEEN 1 AND 100),
    lease_owner TEXT NULL CHECK (
        lease_owner IS NULL OR length(btrim(lease_owner)) BETWEEN 1 AND 160),
    lease_token UUID NULL,
    lease_expires_at TIMESTAMPTZ NULL,
    completed_at TIMESTAMPTZ NULL,
    dead_at TIMESTAMPTZ NULL,
    last_error TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT outbox_jobs_lease_shape_check CHECK (
        (job_state = 20 AND lease_owner IS NOT NULL AND
         lease_token IS NOT NULL AND lease_expires_at IS NOT NULL) OR
        (job_state <> 20 AND lease_owner IS NULL AND
         lease_token IS NULL AND lease_expires_at IS NULL)),
    CONSTRAINT outbox_jobs_terminal_shape_check CHECK (
        (job_state = 30 AND completed_at IS NOT NULL AND dead_at IS NULL) OR
        (job_state = 40 AND completed_at IS NULL AND dead_at IS NOT NULL) OR
        (job_state IN (10, 20) AND completed_at IS NULL AND dead_at IS NULL)),
    CONSTRAINT outbox_jobs_attempt_shape_check CHECK (
        attempt_count <= max_attempts AND
        (job_state = 10 OR attempt_count > 0)),
    CONSTRAINT outbox_jobs_error_shape_check CHECK (
        last_error IS NULL OR length(btrim(last_error)) BETWEEN 1 AND 4000),
    CONSTRAINT outbox_jobs_time_order_check CHECK (
        available_at >= created_at AND updated_at >= created_at AND
        (lease_expires_at IS NULL OR lease_expires_at > updated_at) AND
        (completed_at IS NULL OR completed_at >= created_at) AND
        (dead_at IS NULL OR dead_at >= created_at))
);

CREATE INDEX IF NOT EXISTS ix_outbox_jobs_due
    ON outbox_jobs (available_at, created_at, job_id)
    WHERE job_state IN (10, 20);

CREATE INDEX IF NOT EXISTS ix_outbox_jobs_aggregate
    ON outbox_jobs (aggregate_type, aggregate_id, created_at DESC);

CREATE OR REPLACE FUNCTION enforce_outbox_job_insert()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF NEW.job_state <> 10 OR
       NEW.attempt_count <> 0 OR
       NEW.lease_owner IS NOT NULL OR
       NEW.lease_token IS NOT NULL OR
       NEW.lease_expires_at IS NOT NULL OR
       NEW.completed_at IS NOT NULL OR
       NEW.dead_at IS NOT NULL OR
       NEW.last_error IS NOT NULL OR
       NEW.updated_at IS DISTINCT FROM NEW.created_at THEN
        RAISE EXCEPTION 'outbox jobs must be inserted as untouched pending work';
    END IF;

    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_outbox_job_insert ON outbox_jobs;
CREATE TRIGGER trg_outbox_job_insert
BEFORE INSERT ON outbox_jobs
FOR EACH ROW
EXECUTE FUNCTION enforce_outbox_job_insert();

CREATE OR REPLACE FUNCTION enforce_outbox_job_transition()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF ROW(
        NEW.job_id,
        NEW.job_key,
        NEW.job_type,
        NEW.aggregate_type,
        NEW.aggregate_id,
        NEW.payload,
        NEW.max_attempts,
        NEW.created_at)
       IS DISTINCT FROM ROW(
        OLD.job_id,
        OLD.job_key,
        OLD.job_type,
        OLD.aggregate_type,
        OLD.aggregate_id,
        OLD.payload,
        OLD.max_attempts,
        OLD.created_at) THEN
        RAISE EXCEPTION 'outbox job semantics are immutable';
    END IF;

    IF NEW.updated_at < OLD.updated_at THEN
        RAISE EXCEPTION 'outbox job time cannot move backward';
    END IF;

    IF OLD.job_state = 10 AND NEW.job_state = 20 THEN
        IF NEW.attempt_count <> OLD.attempt_count + 1 OR
           NEW.available_at IS DISTINCT FROM OLD.available_at OR
           NEW.last_error IS DISTINCT FROM OLD.last_error OR
           NEW.available_at > NEW.updated_at THEN
            RAISE EXCEPTION 'invalid pending-to-leased outbox transition';
        END IF;
    ELSIF OLD.job_state = 20 AND NEW.job_state = 20 THEN
        IF NEW.attempt_count <> OLD.attempt_count + 1 OR
           NEW.available_at IS DISTINCT FROM OLD.available_at OR
           NEW.last_error IS DISTINCT FROM OLD.last_error OR
           OLD.lease_expires_at > NEW.updated_at THEN
            RAISE EXCEPTION 'invalid expired-lease reclamation';
        END IF;
    ELSIF OLD.job_state = 20 AND NEW.job_state = 10 THEN
        IF NEW.attempt_count <> OLD.attempt_count OR
           NEW.attempt_count >= NEW.max_attempts OR
           NEW.available_at < NEW.updated_at OR
           NEW.last_error IS NULL OR
           NEW.updated_at >= OLD.lease_expires_at THEN
            RAISE EXCEPTION 'invalid leased-to-pending outbox transition';
        END IF;
    ELSIF OLD.job_state = 20 AND NEW.job_state = 30 THEN
        IF NEW.attempt_count <> OLD.attempt_count OR
           NEW.available_at IS DISTINCT FROM OLD.available_at OR
           NEW.completed_at IS DISTINCT FROM NEW.updated_at OR
           NEW.last_error IS DISTINCT FROM OLD.last_error OR
           NEW.updated_at >= OLD.lease_expires_at THEN
            RAISE EXCEPTION 'invalid leased-to-completed outbox transition';
        END IF;
    ELSIF OLD.job_state = 20 AND NEW.job_state = 40 THEN
        IF NEW.attempt_count <> OLD.attempt_count OR
           NEW.attempt_count <> NEW.max_attempts OR
           NEW.available_at IS DISTINCT FROM OLD.available_at OR
           NEW.dead_at IS DISTINCT FROM NEW.updated_at OR
           NEW.last_error IS NULL THEN
            RAISE EXCEPTION 'invalid leased-to-dead outbox transition';
        END IF;
    ELSE
        RAISE EXCEPTION 'invalid outbox job state transition: % -> %',
            OLD.job_state,
            NEW.job_state;
    END IF;

    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_outbox_job_transition ON outbox_jobs;
CREATE TRIGGER trg_outbox_job_transition
BEFORE UPDATE ON outbox_jobs
FOR EACH ROW
EXECUTE FUNCTION enforce_outbox_job_transition();

CREATE OR REPLACE FUNCTION reject_outbox_job_delete()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'outbox job history cannot be deleted';
END;
$$;

DROP TRIGGER IF EXISTS trg_outbox_job_delete ON outbox_jobs;
CREATE TRIGGER trg_outbox_job_delete
BEFORE DELETE ON outbox_jobs
FOR EACH ROW
EXECUTE FUNCTION reject_outbox_job_delete();
