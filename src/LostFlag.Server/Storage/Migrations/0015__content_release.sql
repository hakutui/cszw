CREATE TABLE IF NOT EXISTS content_release_revisions (
    revision_id UUID PRIMARY KEY,
    release_id TEXT NOT NULL UNIQUE
        CHECK (length(btrim(release_id)) BETWEEN 1 AND 160),
    based_on_revision_id UUID NULL
        REFERENCES content_release_revisions(revision_id),
    content_state INTEGER NOT NULL DEFAULT 0
        CHECK (content_state IN (0, 10, 20, 30, 40, 50)),
    client_revision TEXT NOT NULL
        CHECK (length(btrim(client_revision)) BETWEEN 1 AND 160),
    master_revision TEXT NOT NULL
        CHECK (length(btrim(master_revision)) BETWEEN 1 AND 160),
    resource_revision TEXT NOT NULL
        CHECK (length(btrim(resource_revision)) BETWEEN 1 AND 160),
    translation_revision TEXT NOT NULL
        CHECK (length(btrim(translation_revision)) BETWEEN 1 AND 160),
    activity_revision TEXT NOT NULL
        CHECK (length(btrim(activity_revision)) BETWEEN 1 AND 160),
    gacha_revision TEXT NOT NULL
        CHECK (length(btrim(gacha_revision)) BETWEEN 1 AND 160),
    shop_revision TEXT NOT NULL
        CHECK (length(btrim(shop_revision)) BETWEEN 1 AND 160),
    mission_revision TEXT NOT NULL
        CHECK (length(btrim(mission_revision)) BETWEEN 1 AND 160),
    reward_revision TEXT NOT NULL
        CHECK (length(btrim(reward_revision)) BETWEEN 1 AND 160),
    resource_evidence_reference TEXT NULL,
    resource_evidence_verified_at TIMESTAMPTZ NULL,
    protocol_evidence_reference TEXT NULL,
    protocol_evidence_verified_at TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL,
    created_by TEXT NOT NULL
        CHECK (length(btrim(created_by)) BETWEEN 1 AND 160),
    state_changed_at TIMESTAMPTZ NOT NULL,
    state_changed_by TEXT NOT NULL
        CHECK (length(btrim(state_changed_by)) BETWEEN 1 AND 160),
    published_at TIMESTAMPTZ NULL,
    retired_at TIMESTAMPTZ NULL,
    CONSTRAINT content_release_resource_evidence_pair_check CHECK (
        (resource_evidence_reference IS NULL) =
        (resource_evidence_verified_at IS NULL) AND
        (resource_evidence_reference IS NULL OR
         length(btrim(resource_evidence_reference)) BETWEEN 1 AND 400)),
    CONSTRAINT content_release_protocol_evidence_pair_check CHECK (
        (protocol_evidence_reference IS NULL) =
        (protocol_evidence_verified_at IS NULL) AND
        (protocol_evidence_reference IS NULL OR
         length(btrim(protocol_evidence_reference)) BETWEEN 1 AND 400)),
    CONSTRAINT content_release_state_evidence_check CHECK (
        ((content_state < 20 AND resource_evidence_reference IS NULL) OR
         (content_state >= 20 AND resource_evidence_reference IS NOT NULL)) AND
        ((content_state < 30 AND protocol_evidence_reference IS NULL) OR
         (content_state >= 30 AND protocol_evidence_reference IS NOT NULL))),
    CONSTRAINT content_release_publication_time_check CHECK (
        (content_state < 40 AND published_at IS NULL) OR
        (content_state >= 40 AND published_at IS NOT NULL)),
    CONSTRAINT content_release_retirement_time_check CHECK (
        (content_state = 50 AND retired_at IS NOT NULL) OR
        (content_state <> 50 AND retired_at IS NULL)),
    CONSTRAINT content_release_time_order_check CHECK (
        state_changed_at >= created_at AND
        (resource_evidence_verified_at IS NULL OR
         resource_evidence_verified_at <= state_changed_at) AND
        (protocol_evidence_verified_at IS NULL OR
         protocol_evidence_verified_at <= state_changed_at) AND
        (published_at IS NULL OR published_at >= created_at) AND
        (retired_at IS NULL OR
         (published_at IS NOT NULL AND retired_at >= published_at))),
    CONSTRAINT content_release_not_self_based_check CHECK (
        based_on_revision_id IS NULL OR based_on_revision_id <> revision_id)
);

CREATE INDEX IF NOT EXISTS ix_content_release_revisions_history
    ON content_release_revisions (created_at DESC, revision_id DESC);

CREATE UNIQUE INDEX IF NOT EXISTS ux_content_release_one_published
    ON content_release_revisions ((1))
    WHERE content_state = 40;

CREATE OR REPLACE FUNCTION enforce_content_release_revision_insert()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    rollback_source_matches BOOLEAN;
BEGIN
    IF NEW.content_state <> 0 OR
       NEW.resource_evidence_reference IS NOT NULL OR
       NEW.resource_evidence_verified_at IS NOT NULL OR
       NEW.protocol_evidence_reference IS NOT NULL OR
       NEW.protocol_evidence_verified_at IS NOT NULL OR
       NEW.published_at IS NOT NULL OR
       NEW.retired_at IS NOT NULL OR
       NEW.state_changed_at IS DISTINCT FROM NEW.created_at OR
       NEW.state_changed_by IS DISTINCT FROM NEW.created_by THEN
        RAISE EXCEPTION 'content release revisions must be inserted as drafts';
    END IF;

    IF NEW.based_on_revision_id IS NOT NULL THEN
        EXECUTE format(
            'SELECT EXISTS (' ||
            'SELECT 1 FROM %I.%I AS source ' ||
            'WHERE source.revision_id = $1 ' ||
            'AND source.content_state IN (40, 50) ' ||
            'AND source.client_revision = $2 ' ||
            'AND source.master_revision = $3 ' ||
            'AND source.resource_revision = $4 ' ||
            'AND source.translation_revision = $5 ' ||
            'AND source.activity_revision = $6 ' ||
            'AND source.gacha_revision = $7 ' ||
            'AND source.shop_revision = $8 ' ||
            'AND source.mission_revision = $9 ' ||
            'AND source.reward_revision = $10)',
            TG_TABLE_SCHEMA,
            TG_TABLE_NAME)
        INTO rollback_source_matches
        USING NEW.based_on_revision_id,
              NEW.client_revision,
              NEW.master_revision,
              NEW.resource_revision,
              NEW.translation_revision,
              NEW.activity_revision,
              NEW.gacha_revision,
              NEW.shop_revision,
              NEW.mission_revision,
              NEW.reward_revision;

        IF NOT rollback_source_matches THEN
            RAISE EXCEPTION 'content release rollback must copy a published or retired snapshot';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_content_release_revision_insert
    ON content_release_revisions;
CREATE TRIGGER trg_content_release_revision_insert
BEFORE INSERT ON content_release_revisions
FOR EACH ROW
EXECUTE FUNCTION enforce_content_release_revision_insert();

CREATE OR REPLACE FUNCTION enforce_content_release_revision_transition()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF ROW(
        NEW.revision_id,
        NEW.release_id,
        NEW.based_on_revision_id,
        NEW.client_revision,
        NEW.master_revision,
        NEW.resource_revision,
        NEW.translation_revision,
        NEW.activity_revision,
        NEW.gacha_revision,
        NEW.shop_revision,
        NEW.mission_revision,
        NEW.reward_revision,
        NEW.created_at,
        NEW.created_by)
       IS DISTINCT FROM ROW(
        OLD.revision_id,
        OLD.release_id,
        OLD.based_on_revision_id,
        OLD.client_revision,
        OLD.master_revision,
        OLD.resource_revision,
        OLD.translation_revision,
        OLD.activity_revision,
        OLD.gacha_revision,
        OLD.shop_revision,
        OLD.mission_revision,
        OLD.reward_revision,
        OLD.created_at,
        OLD.created_by) THEN
        RAISE EXCEPTION 'content release snapshot columns are immutable';
    END IF;

    IF NOT (
        (OLD.content_state = 0 AND NEW.content_state = 10) OR
        (OLD.content_state = 10 AND NEW.content_state = 20) OR
        (OLD.content_state = 20 AND NEW.content_state = 30) OR
        (OLD.content_state = 30 AND NEW.content_state = 40) OR
        (OLD.content_state = 40 AND NEW.content_state = 50)) THEN
        RAISE EXCEPTION 'invalid content release transition: % -> %',
            OLD.content_state,
            NEW.content_state;
    END IF;

    IF NEW.state_changed_at < OLD.state_changed_at THEN
        RAISE EXCEPTION 'content release state time cannot move backward';
    END IF;

    IF OLD.published_at IS NOT NULL AND
       NEW.published_at IS DISTINCT FROM OLD.published_at THEN
        RAISE EXCEPTION 'content release published time is immutable';
    END IF;

    IF NEW.content_state = 40 AND
       NEW.published_at IS DISTINCT FROM NEW.state_changed_at THEN
        RAISE EXCEPTION 'content release publication time must match its state transition';
    END IF;

    IF NEW.content_state = 50 AND
       NEW.retired_at IS DISTINCT FROM NEW.state_changed_at THEN
        RAISE EXCEPTION 'content release retirement time must match its state transition';
    END IF;

    IF OLD.resource_evidence_reference IS NOT NULL AND ROW(
        NEW.resource_evidence_reference,
        NEW.resource_evidence_verified_at)
       IS DISTINCT FROM ROW(
        OLD.resource_evidence_reference,
        OLD.resource_evidence_verified_at) THEN
        RAISE EXCEPTION 'content release resource evidence is immutable';
    END IF;

    IF OLD.protocol_evidence_reference IS NOT NULL AND ROW(
        NEW.protocol_evidence_reference,
        NEW.protocol_evidence_verified_at)
       IS DISTINCT FROM ROW(
        OLD.protocol_evidence_reference,
        OLD.protocol_evidence_verified_at) THEN
        RAISE EXCEPTION 'content release protocol evidence is immutable';
    END IF;

    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_content_release_revision_transition
    ON content_release_revisions;
CREATE TRIGGER trg_content_release_revision_transition
BEFORE UPDATE ON content_release_revisions
FOR EACH ROW
EXECUTE FUNCTION enforce_content_release_revision_transition();

CREATE OR REPLACE FUNCTION reject_content_release_revision_delete()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'content release history cannot be deleted';
END;
$$;

DROP TRIGGER IF EXISTS trg_content_release_revision_delete
    ON content_release_revisions;
CREATE TRIGGER trg_content_release_revision_delete
BEFORE DELETE ON content_release_revisions
FOR EACH ROW
EXECUTE FUNCTION reject_content_release_revision_delete();
