ALTER TABLE content_release_revisions
    ADD COLUMN IF NOT EXISTS mainline_revision TEXT NOT NULL
        DEFAULT 'mainline-unpublished/v1';

ALTER TABLE content_release_revisions
    ALTER COLUMN mainline_revision DROP DEFAULT;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'content_release_mainline_revision_text_check'
          AND conrelid = 'content_release_revisions'::regclass) THEN
        ALTER TABLE content_release_revisions
            ADD CONSTRAINT content_release_mainline_revision_text_check
            CHECK (length(btrim(mainline_revision)) BETWEEN 1 AND 160);
    END IF;
END;
$$;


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
            'AND source.mainline_revision = $6 ' ||
            'AND source.activity_revision = $7 ' ||
            'AND source.gacha_revision = $8 ' ||
            'AND source.shop_revision = $9 ' ||
            'AND source.mission_revision = $10 ' ||
            'AND source.reward_revision = $11)',
            TG_TABLE_SCHEMA,
            TG_TABLE_NAME)
        INTO rollback_source_matches
        USING NEW.based_on_revision_id,
              NEW.client_revision,
              NEW.master_revision,
              NEW.resource_revision,
              NEW.translation_revision,
              NEW.mainline_revision,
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
        NEW.mainline_revision,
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
        OLD.mainline_revision,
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
