SET LOCAL lock_timeout = '5s';

ALTER TABLE event_release_deployments DROP CONSTRAINT event_release_deployments_no_overlap;
ALTER TABLE event_release_deployments ADD CONSTRAINT event_release_deployments_no_overlap
    EXCLUDE USING gist (tstzrange(starts_at, COALESCE(retired_at, ends_at), '[)') WITH &&);

DO $$
DECLARE target TEXT;
BEGIN
    FOREACH target IN ARRAY ARRAY['event_shop_revisions', 'event_shop_balances',
        'event_shop_purchase_limits', 'event_shop_orders', 'event_shop_ledger',
        'local_release_preparation_recovery_journal', 'launch_event_mission_claims']
    LOOP
        EXECUTE format('ALTER TABLE %I DROP CONSTRAINT %I', target, target || '_event_group_id_check');
        EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I CHECK (event_group_id BETWEEN 1 AND 5)',
            target, target || '_event_group_id_check');
    END LOOP;
END;
$$;

ALTER TABLE event_shop_revisions DROP CONSTRAINT ck_event_shop_revisions_config_version;
ALTER TABLE event_shop_revisions ADD CONSTRAINT ck_event_shop_revisions_config_version CHECK (
    config_version IN ('public-beta-v1', 'event1-points-v2') OR
    config_version = 'launch-event-' || event_group_id || '-wiki-v1' OR
    config_version = 'launch-event-' || event_group_id || '-shared-v2');

ALTER TABLE launch_event_login_deliveries DROP CONSTRAINT launch_event_login_deliveries_login_bonus_id_check;
ALTER TABLE launch_event_login_deliveries ADD CONSTRAINT launch_event_login_deliveries_login_bonus_id_check
    CHECK (login_bonus_id IN (1001,2001,3001,4001,5001,5004));

CREATE TABLE activity_schedule_end_amendments (
    amendment_id BIGSERIAL PRIMARY KEY,
    schedule_revision_id UUID NOT NULL REFERENCES content_release_schedules(revision_id),
    deployment_id UUID NOT NULL REFERENCES event_release_deployments(deployment_id),
    previous_ends_at TIMESTAMPTZ NOT NULL,
    ends_at TIMESTAMPTZ NOT NULL CHECK (ends_at < previous_ends_at),
    amended_at TIMESTAMPTZ NOT NULL,
    amended_by TEXT NOT NULL CHECK (length(btrim(amended_by)) BETWEEN 1 AND 160),
    reason TEXT NOT NULL CHECK (length(btrim(reason)) BETWEEN 1 AND 1024),
    transaction_id BIGINT NOT NULL,
    UNIQUE (schedule_revision_id, previous_ends_at)
);

CREATE FUNCTION reject_activity_amendment_mutation() RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'activity schedule amendment history is immutable';
END;
$$;
CREATE TRIGGER trg_activity_amendment_immutable BEFORE UPDATE OR DELETE
    ON activity_schedule_end_amendments FOR EACH ROW EXECUTE FUNCTION reject_activity_amendment_mutation();

CREATE OR REPLACE FUNCTION enforce_content_release_schedule_change()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'content release schedule history cannot be deleted';
    END IF;
    -- A current window can only be shortened by the audited operation below.
    IF NEW.ends_at < OLD.ends_at AND OLD.activity_only AND OLD.activated_at IS NOT NULL
       AND ROW(NEW.revision_id, NEW.starts_at, NEW.scheduled_at, NEW.scheduled_by,
           NEW.activity_only, NEW.activated_at, NEW.activated_revision_id, NEW.cancelled_at, NEW.cancelled_by)
       IS NOT DISTINCT FROM
       ROW(OLD.revision_id, OLD.starts_at, OLD.scheduled_at, OLD.scheduled_by,
           OLD.activity_only, OLD.activated_at, OLD.activated_revision_id, OLD.cancelled_at, OLD.cancelled_by)
       AND EXISTS (SELECT 1 FROM activity_schedule_end_amendments a
           WHERE a.schedule_revision_id = OLD.revision_id AND a.previous_ends_at = OLD.ends_at
             AND a.ends_at = NEW.ends_at AND a.transaction_id = txid_current()) THEN
        RETURN NEW;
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

CREATE FUNCTION shorten_current_activity_schedule(
    target_revision UUID, expected_ends_at TIMESTAMPTZ, new_ends_at TIMESTAMPTZ,
    actor TEXT, amendment_reason TEXT) RETURNS BIGINT LANGUAGE plpgsql AS $$
DECLARE
    schedule content_release_schedules%ROWTYPE;
    deployment event_release_deployments%ROWTYPE;
    sampled_at TIMESTAMPTZ;
    amendment BIGINT;
BEGIN
    PERFORM pg_advisory_xact_lock(hashtext('lostflag:content-publication:mutate'));
    SELECT * INTO STRICT schedule FROM content_release_schedules WHERE revision_id = target_revision FOR UPDATE;
    sampled_at := clock_timestamp();
    IF NOT schedule.activity_only OR schedule.activated_at IS NULL OR schedule.cancelled_at IS NOT NULL
       OR schedule.ends_at <> expected_ends_at OR new_ends_at >= schedule.ends_at
       OR new_ends_at <= sampled_at OR sampled_at < schedule.starts_at THEN
        RAISE EXCEPTION 'activity window amendment conflicts with current schedule';
    END IF;
    SELECT d.* INTO STRICT deployment FROM event_release_deployments d
        JOIN content_release_revisions c ON c.revision_id = schedule.activated_revision_id
        WHERE c.content_state = 40 AND d.revision_id::TEXT = c.activity_revision
          AND d.starts_at = schedule.starts_at AND d.ends_at = schedule.ends_at AND d.retired_at IS NULL
        FOR UPDATE OF d;
    INSERT INTO activity_schedule_end_amendments
        (schedule_revision_id, deployment_id, previous_ends_at, ends_at, amended_at, amended_by, reason, transaction_id)
        VALUES (target_revision, deployment.deployment_id, expected_ends_at, new_ends_at,
            sampled_at, actor, amendment_reason, txid_current()) RETURNING amendment_id INTO amendment;
    UPDATE event_release_deployments SET ends_at = new_ends_at WHERE deployment_id = deployment.deployment_id;
    UPDATE content_release_schedules SET ends_at = new_ends_at WHERE revision_id = target_revision;
    RETURN amendment;
END;
$$;
