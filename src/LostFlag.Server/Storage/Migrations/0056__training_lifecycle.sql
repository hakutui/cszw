SET LOCAL lock_timeout = '5s';

ALTER TABLE content_release_revisions
    ADD COLUMN IF NOT EXISTS training_revision TEXT NOT NULL
        DEFAULT 'training-unpublished/v1';

ALTER TABLE content_release_revisions
    ALTER COLUMN training_revision DROP DEFAULT;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'content_release_training_revision_text_check'
          AND conrelid = 'content_release_revisions'::regclass) THEN
        ALTER TABLE content_release_revisions
            ADD CONSTRAINT content_release_training_revision_text_check
            CHECK (length(btrim(training_revision)) BETWEEN 1 AND 160);
    END IF;
END;
$$;

CREATE TABLE IF NOT EXISTS player_training_daily_usage (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    category_id INTEGER NOT NULL CHECK (category_id = 4),
    business_date DATE NOT NULL,
    used_count INTEGER NOT NULL DEFAULT 0 CHECK (used_count >= 0),
    recovery_count INTEGER NOT NULL DEFAULT 0 CHECK (recovery_count >= 0),
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, category_id, business_date)
);

CREATE TABLE IF NOT EXISTS player_training_stage_progress (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    stage_id INTEGER NOT NULL CHECK (stage_id IN (401, 402, 403)),
    clear_count INTEGER NOT NULL DEFAULT 0 CHECK (clear_count >= 0),
    mission_mask INTEGER NOT NULL DEFAULT 0 CHECK (mission_mask BETWEEN 0 AND 7),
    first_cleared_at TIMESTAMPTZ NULL,
    last_cleared_at TIMESTAMPTZ NULL,
    last_clear_deck_json JSONB NOT NULL DEFAULT '[]'::jsonb,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, stage_id),
    CHECK (
        (clear_count = 0 AND first_cleared_at IS NULL) OR
        (clear_count > 0 AND first_cleared_at IS NOT NULL))
);

CREATE TABLE IF NOT EXISTS training_tickets (
    ticket_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    session_fingerprint TEXT NOT NULL,
    category_id INTEGER NOT NULL CHECK (category_id = 4),
    stage_id INTEGER NOT NULL CHECK (stage_id IN (401, 402, 403)),
    deck_json JSONB NOT NULL,
    request_fingerprint TEXT NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    business_date DATE NOT NULL,
    training_revision TEXT NOT NULL
        CHECK (length(btrim(training_revision)) BETWEEN 1 AND 160),
    reward_revision TEXT NOT NULL
        CHECK (length(btrim(reward_revision)) BETWEEN 1 AND 160),
    content_release_revision_id UUID NULL
        REFERENCES content_release_revisions(revision_id) ON DELETE RESTRICT,
    reward_snapshot_json JSONB NOT NULL,
    state TEXT NOT NULL CHECK (state IN ('active', 'completed', 'expired')),
    completed_operation_id TEXT NULL,
    completed_request_fingerprint TEXT NULL,
    completed_response_json TEXT NULL,
    completed_at TIMESTAMPTZ NULL,
    expired_at TIMESTAMPTZ NULL,
    CHECK (
        (state = 'active' AND completed_operation_id IS NULL AND
         completed_request_fingerprint IS NULL AND completed_response_json IS NULL AND
         completed_at IS NULL AND expired_at IS NULL) OR
        (state = 'completed' AND completed_operation_id IS NOT NULL AND
         completed_request_fingerprint IS NOT NULL AND completed_response_json IS NOT NULL AND
         completed_at IS NOT NULL AND expired_at IS NULL) OR
        (state = 'expired' AND expired_at IS NOT NULL))
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_training_tickets_active_user
    ON training_tickets (user_id)
    WHERE state = 'active';

CREATE INDEX IF NOT EXISTS ix_training_tickets_session_history
    ON training_tickets (user_id, session_fingerprint, started_at DESC);

CREATE TABLE IF NOT EXISTS training_operations (
    operation_row_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    route TEXT NOT NULL CHECK (route IN (
        'training_finish', 'training_skip', 'training_limit_recovery')),
    operation_id TEXT NOT NULL,
    request_fingerprint TEXT NOT NULL,
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, route, operation_id)
);

CREATE INDEX IF NOT EXISTS ix_training_operations_user_history
    ON training_operations (user_id, created_at DESC, operation_row_id DESC);

CREATE TABLE IF NOT EXISTS training_reward_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    ticket_id UUID NULL REFERENCES training_tickets(ticket_id) ON DELETE RESTRICT,
    operation_id TEXT NOT NULL,
    source_key TEXT NOT NULL,
    stage_id INTEGER NOT NULL CHECK (stage_id IN (401, 402, 403)),
    assortment_type INTEGER NOT NULL,
    asset_id BIGINT NOT NULL,
    amount BIGINT NOT NULL CHECK (amount > 0),
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, source_key)
);

CREATE INDEX IF NOT EXISTS ix_training_reward_ledger_user_history
    ON training_reward_ledger (user_id, created_at, ledger_id);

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
            'AND source.training_revision = $7 ' ||
            'AND source.activity_revision = $8 ' ||
            'AND source.gacha_revision = $9 ' ||
            'AND source.shop_revision = $10 ' ||
            'AND source.mission_revision = $11 ' ||
            'AND source.reward_revision = $12)',
            TG_TABLE_SCHEMA,
            TG_TABLE_NAME)
        INTO rollback_source_matches
        USING NEW.based_on_revision_id,
              NEW.client_revision,
              NEW.master_revision,
              NEW.resource_revision,
              NEW.translation_revision,
              NEW.mainline_revision,
              NEW.training_revision,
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
        NEW.training_revision,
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
        OLD.training_revision,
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
