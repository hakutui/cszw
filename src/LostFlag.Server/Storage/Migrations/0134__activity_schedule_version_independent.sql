ALTER TABLE content_release_schedules
    ADD COLUMN activity_only BOOLEAN NOT NULL DEFAULT FALSE,
    ADD COLUMN activated_revision_id UUID NULL REFERENCES content_release_revisions(revision_id),
    ADD CONSTRAINT ck_content_schedule_activation_revision CHECK (
        activated_revision_id IS NULL OR (activated_at IS NOT NULL AND cancelled_at IS NULL));

CREATE OR REPLACE FUNCTION enforce_content_release_schedule_change()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'content release schedule history cannot be deleted';
    END IF;
    IF ROW(NEW.revision_id, NEW.starts_at, NEW.ends_at, NEW.scheduled_at, NEW.scheduled_by, NEW.activity_only)
       IS DISTINCT FROM
       ROW(OLD.revision_id, OLD.starts_at, OLD.ends_at, OLD.scheduled_at, OLD.scheduled_by, OLD.activity_only)
       OR OLD.activated_at IS NOT NULL OR OLD.cancelled_at IS NOT NULL
       OR (NEW.activated_at IS NULL AND NEW.cancelled_at IS NULL)
       OR (NEW.activated_at IS NOT NULL AND NEW.activated_revision_id IS NULL)
       OR (NEW.activated_at IS NULL AND NEW.activated_revision_id IS NOT NULL) THEN
        RAISE EXCEPTION 'invalid content release schedule change';
    END IF;
    RETURN NEW;
END;
$$;
