CREATE TABLE IF NOT EXISTS event_release_revisions (
    revision_id UUID PRIMARY KEY,
    event_group_id INTEGER NOT NULL CHECK (event_group_id BETWEEN 1 AND 5),
    event_top_group_id INTEGER NOT NULL,
    root_event_id INTEGER NOT NULL,
    root_chapter_id INTEGER NOT NULL,
    content_state INTEGER NOT NULL DEFAULT 30 CHECK (content_state IN (10, 20, 30, 40)),
    unlock_policy INTEGER NOT NULL DEFAULT 0 CHECK (unlock_policy IN (0, 1)),
    published_stage_ids INTEGER[] NOT NULL DEFAULT '{}',
    published_exhibition_stage_ids INTEGER[] NOT NULL DEFAULT '{}',
    published_episode_ids INTEGER[] NOT NULL DEFAULT '{}',
    resource_evidence_reference TEXT NULL,
    resource_evidence_verified_at TIMESTAMPTZ NULL,
    protocol_evidence_reference TEXT NULL,
    protocol_evidence_verified_at TIMESTAMPTZ NULL,
    snapshot_version INTEGER NOT NULL DEFAULT 1,
    created_at TIMESTAMPTZ NOT NULL
);

ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS content_state INTEGER NOT NULL DEFAULT 30;
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS unlock_policy INTEGER NOT NULL DEFAULT 0;
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS published_stage_ids INTEGER[] NOT NULL DEFAULT '{}';
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS published_exhibition_stage_ids INTEGER[] NOT NULL DEFAULT '{}';
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS published_episode_ids INTEGER[] NOT NULL DEFAULT '{}';
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS resource_evidence_reference TEXT NULL;
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS resource_evidence_verified_at TIMESTAMPTZ NULL;
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS protocol_evidence_reference TEXT NULL;
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS protocol_evidence_verified_at TIMESTAMPTZ NULL;
ALTER TABLE event_release_revisions
    ADD COLUMN IF NOT EXISTS snapshot_version INTEGER NOT NULL DEFAULT 0;
ALTER TABLE event_release_revisions
    DROP CONSTRAINT IF EXISTS event_release_revisions_content_state_check;
ALTER TABLE event_release_revisions
    ADD CONSTRAINT event_release_revisions_content_state_check
    CHECK (content_state IN (10, 20, 30, 40));
ALTER TABLE event_release_revisions
    DROP CONSTRAINT IF EXISTS event_release_revisions_unlock_policy_check;
ALTER TABLE event_release_revisions
    ADD CONSTRAINT event_release_revisions_unlock_policy_check
    CHECK (unlock_policy IN (0, 1));

CREATE TABLE IF NOT EXISTS event_release_deployments (
    deployment_id UUID PRIMARY KEY,
    revision_id UUID NOT NULL REFERENCES event_release_revisions(revision_id),
    event_group_id INTEGER NOT NULL CHECK (event_group_id BETWEEN 1 AND 5),
    starts_at TIMESTAMPTZ NOT NULL,
    ends_at TIMESTAMPTZ NOT NULL,
    published_at TIMESTAMPTZ NOT NULL,
    retired_at TIMESTAMPTZ NULL,
    replaces_deployment_id UUID NULL REFERENCES event_release_deployments(deployment_id),
    CONSTRAINT event_release_deployments_window_check CHECK (starts_at < ends_at),
    CONSTRAINT event_release_deployments_retirement_check CHECK (
        retired_at IS NULL OR (retired_at >= starts_at AND retired_at < ends_at))
);

CREATE INDEX IF NOT EXISTS ix_event_release_revisions_created_at
    ON event_release_revisions (created_at DESC, revision_id DESC);
CREATE INDEX IF NOT EXISTS ix_event_release_deployments_history
    ON event_release_deployments (starts_at DESC, published_at DESC, deployment_id DESC);

ALTER TABLE event_release_deployments
    DROP CONSTRAINT IF EXISTS event_release_deployments_no_overlap;
ALTER TABLE event_release_deployments
    ADD CONSTRAINT event_release_deployments_no_overlap
    EXCLUDE USING gist (
        tstzrange(
            starts_at,
            COALESCE(retired_at, ends_at),
            '[)') WITH &&)
    WHERE (event_group_id <> 4);

-- Legacy deployments must supply their original publication lists separately.
CREATE TABLE IF NOT EXISTS catalog_event_publications (
    event_group_id INTEGER PRIMARY KEY,
    stage_ids INTEGER[] NOT NULL,
    episode_ids INTEGER[] NOT NULL
);
UPDATE event_release_revisions AS r
SET published_stage_ids = p.stage_ids,
    published_exhibition_stage_ids = '{}',
    published_episode_ids = p.episode_ids,
    snapshot_version = 1
FROM catalog_event_publications AS p
WHERE r.snapshot_version = 0 AND r.event_group_id = p.event_group_id;
DO $$ BEGIN
    IF EXISTS (SELECT 1 FROM event_release_revisions WHERE snapshot_version = 0) THEN
        RAISE EXCEPTION 'Missing legacy publication data';
    END IF;
END $$;

UPDATE event_release_revisions AS revision
SET content_state = 40
WHERE content_state = 30
  AND EXISTS (
      SELECT 1
      FROM event_release_deployments AS deployment
      WHERE deployment.revision_id = revision.revision_id);
