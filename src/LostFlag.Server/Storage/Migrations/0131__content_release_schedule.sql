CREATE TABLE content_release_schedules (
    revision_id UUID PRIMARY KEY REFERENCES content_release_revisions(revision_id),
    starts_at TIMESTAMPTZ NOT NULL,
    ends_at TIMESTAMPTZ NOT NULL,
    scheduled_at TIMESTAMPTZ NOT NULL,
    scheduled_by TEXT NOT NULL CHECK (length(btrim(scheduled_by)) BETWEEN 1 AND 160),
    activated_at TIMESTAMPTZ NULL,
    cancelled_at TIMESTAMPTZ NULL,
    cancelled_by TEXT NULL,
    CHECK (scheduled_at < starts_at AND starts_at < ends_at),
    CHECK (activated_at IS NULL OR (starts_at <= activated_at AND activated_at < ends_at)),
    CHECK ((cancelled_at IS NULL) = (cancelled_by IS NULL)),
    CHECK (cancelled_at IS NULL OR
        (cancelled_at >= scheduled_at AND length(btrim(cancelled_by)) BETWEEN 1 AND 160)),
    CHECK (activated_at IS NULL OR cancelled_at IS NULL)
);

CREATE INDEX ix_content_release_schedule_pending
    ON content_release_schedules (starts_at, ends_at)
    WHERE activated_at IS NULL AND cancelled_at IS NULL;

CREATE FUNCTION enforce_content_release_schedule_change()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'content release schedule history cannot be deleted';
    END IF;
    IF ROW(NEW.revision_id, NEW.starts_at, NEW.ends_at, NEW.scheduled_at, NEW.scheduled_by)
       IS DISTINCT FROM
       ROW(OLD.revision_id, OLD.starts_at, OLD.ends_at, OLD.scheduled_at, OLD.scheduled_by)
       OR OLD.activated_at IS NOT NULL OR OLD.cancelled_at IS NOT NULL
       OR (NEW.activated_at IS NULL AND NEW.cancelled_at IS NULL) THEN
        RAISE EXCEPTION 'invalid content release schedule change';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER trg_content_release_schedule_change
    BEFORE UPDATE OR DELETE ON content_release_schedules
    FOR EACH ROW EXECUTE FUNCTION enforce_content_release_schedule_change();
