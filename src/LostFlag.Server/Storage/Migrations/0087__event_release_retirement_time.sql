SET LOCAL lock_timeout = '5s';

ALTER TABLE event_release_deployments
    DROP CONSTRAINT IF EXISTS event_release_deployments_retired_after_published_check;

ALTER TABLE event_release_deployments
    ADD CONSTRAINT event_release_deployments_retired_after_published_check
    CHECK (retired_at IS NULL OR retired_at >= published_at) NOT VALID;
