SET LOCAL lock_timeout = '5s';

ALTER TABLE event_release_deployments
    DROP CONSTRAINT IF EXISTS event_release_deployments_retired_after_published_check;

DO $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM event_release_deployments
        WHERE retired_at IS NOT NULL
          AND retired_at < published_at
          AND published_at >= ends_at)
    THEN
        RAISE EXCEPTION
            'Cannot safely repair event release retirement chronology when published_at is not before ends_at.';
    END IF;
END
$$;

UPDATE event_release_deployments
SET retired_at = published_at
WHERE retired_at IS NOT NULL
  AND retired_at < published_at
  AND published_at < ends_at;

ALTER TABLE event_release_deployments
    ADD CONSTRAINT event_release_deployments_retired_after_published_check
    CHECK (retired_at IS NULL OR retired_at >= published_at);

CREATE TABLE IF NOT EXISTS local_release_preparation_recovery_journal (
    release_id TEXT PRIMARY KEY
        CHECK (length(btrim(release_id)) BETWEEN 1 AND 128),
    deployment_id UUID NOT NULL UNIQUE
        REFERENCES event_release_deployments(deployment_id) ON DELETE RESTRICT,
    revision_id UUID NOT NULL
        REFERENCES event_release_revisions(revision_id) ON DELETE RESTRICT,
    event_group_id INTEGER NOT NULL CHECK (event_group_id IN (1, 2, 3, 5)),
    starts_at TIMESTAMPTZ NOT NULL,
    ends_at TIMESTAMPTZ NOT NULL,
    published_at TIMESTAMPTZ NOT NULL,
    retired_at TIMESTAMPTZ NOT NULL,
    replaces_deployment_id UUID NULL
        REFERENCES event_release_deployments(deployment_id) ON DELETE RESTRICT,
    created_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT local_release_preparation_recovery_window_check
        CHECK (starts_at < ends_at),
    CONSTRAINT local_release_preparation_recovery_retirement_check
        CHECK (starts_at <= retired_at AND retired_at < ends_at),
    CONSTRAINT local_release_preparation_recovery_published_check
        CHECK (published_at <= retired_at)
);
