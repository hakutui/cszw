SET LOCAL lock_timeout = '5s';

ALTER TABLE players
    ADD COLUMN IF NOT EXISTS user_rank INTEGER NOT NULL DEFAULT 1,
    ADD COLUMN IF NOT EXISTS user_exp INTEGER NOT NULL DEFAULT 0;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_players_user_rank'
          AND conrelid = 'players'::regclass) THEN
        ALTER TABLE players
            ADD CONSTRAINT ck_players_user_rank
            CHECK (user_rank >= 1);
    END IF;

    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_players_user_exp'
          AND conrelid = 'players'::regclass) THEN
        ALTER TABLE players
            ADD CONSTRAINT ck_players_user_exp
            CHECK (user_exp >= 0);
    END IF;
END;
$$;

ALTER TABLE content_release_revisions
    ADD COLUMN IF NOT EXISTS player_growth_revision TEXT NOT NULL
        DEFAULT 'battle-growth-unpublished/v1';

ALTER TABLE content_release_revisions
    ALTER COLUMN player_growth_revision DROP DEFAULT;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'content_release_player_growth_revision_text_check'
          AND conrelid = 'content_release_revisions'::regclass) THEN
        ALTER TABLE content_release_revisions
            ADD CONSTRAINT content_release_player_growth_revision_text_check
            CHECK (length(btrim(player_growth_revision)) BETWEEN 1 AND 160);
    END IF;
END;
$$;

ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS growth_revision TEXT NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_battle_tickets_growth_revision'
          AND conrelid = 'battle_tickets'::regclass) THEN
        ALTER TABLE battle_tickets
            ADD CONSTRAINT ck_battle_tickets_growth_revision
            CHECK (
                growth_revision IS NULL OR
                length(btrim(growth_revision)) BETWEEN 1 AND 160);
    END IF;
END;
$$;

ALTER TABLE player_battle_stamina
    DROP CONSTRAINT IF EXISTS player_battle_stamina_max_stamina_check;

-- Old rankless saves used a compatibility cap of 100. Move idle players to
-- the official Rank 1 cap while preserving every active reservation exactly;
-- a later growth-enabled start reconciles those retained rows after the old
-- ticket has completed or expired.
UPDATE player_battle_stamina AS stamina
SET max_stamina = 40,
    current_stamina = LEAST(stamina.current_stamina, 40),
    reserved_stamina = 0,
    updated_at = NOW()
WHERE NOT EXISTS (
    SELECT 1
    FROM battle_tickets AS ticket
    WHERE ticket.user_id = stamina.user_id
      AND ticket.state = 'active');

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_player_battle_stamina_max_stamina'
          AND conrelid = 'player_battle_stamina'::regclass) THEN
        ALTER TABLE player_battle_stamina
            ADD CONSTRAINT ck_player_battle_stamina_max_stamina
            CHECK (max_stamina BETWEEN 1 AND 338);
    END IF;
END;
$$;

CREATE TABLE IF NOT EXISTS battle_player_growth_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    ticket_id UUID NOT NULL UNIQUE REFERENCES battle_tickets(ticket_id) ON DELETE RESTRICT,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    growth_revision TEXT NOT NULL
        CHECK (length(btrim(growth_revision)) BETWEEN 1 AND 160),
    before_rank INTEGER NOT NULL CHECK (before_rank BETWEEN 1 AND 150),
    before_exp BIGINT NOT NULL CHECK (before_exp >= 0),
    after_rank INTEGER NOT NULL CHECK (after_rank BETWEEN before_rank AND 150),
    after_exp BIGINT NOT NULL CHECK (after_exp >= before_exp),
    before_max_stamina INTEGER NOT NULL CHECK (before_max_stamina BETWEEN 1 AND 338),
    after_max_stamina INTEGER NOT NULL CHECK (after_max_stamina BETWEEN 1 AND 338),
    user_exp_delta BIGINT NOT NULL CHECK (
        user_exp_delta >= 0 AND after_exp - before_exp = user_exp_delta),
    created_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_battle_player_growth_ledger_user_history
    ON battle_player_growth_ledger (user_id, created_at, ledger_id);

CREATE TABLE IF NOT EXISTS battle_unit_growth_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    ticket_id UUID NOT NULL REFERENCES battle_tickets(ticket_id) ON DELETE RESTRICT,
    user_id BIGINT NOT NULL,
    unit_id INTEGER NOT NULL,
    growth_revision TEXT NOT NULL
        CHECK (length(btrim(growth_revision)) BETWEEN 1 AND 160),
    before_level INTEGER NOT NULL CHECK (before_level BETWEEN 1 AND 150),
    before_exp BIGINT NOT NULL CHECK (before_exp >= 0),
    after_level INTEGER NOT NULL CHECK (after_level BETWEEN before_level AND 150),
    after_exp BIGINT NOT NULL CHECK (after_exp >= before_exp),
    unit_exp_delta BIGINT NOT NULL CHECK (
        unit_exp_delta >= 0 AND after_exp - before_exp = unit_exp_delta),
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (ticket_id, unit_id),
    FOREIGN KEY (user_id) REFERENCES players(user_id) ON DELETE CASCADE,
    FOREIGN KEY (user_id, unit_id)
        REFERENCES player_units(user_id, unit_id)
        ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS ix_battle_unit_growth_ledger_user_history
    ON battle_unit_growth_ledger (user_id, created_at, ledger_id);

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
            'AND source.player_growth_revision = $8 ' ||
            'AND source.activity_revision = $9 ' ||
            'AND source.gacha_revision = $10 ' ||
            'AND source.shop_revision = $11 ' ||
            'AND source.mission_revision = $12 ' ||
            'AND source.reward_revision = $13)',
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
              NEW.player_growth_revision,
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
        NEW.player_growth_revision,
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
        OLD.player_growth_revision,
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

CREATE OR REPLACE FUNCTION enforce_battle_ticket_snapshot_immutable()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF ROW(
        NEW.ticket_id,
        NEW.user_id,
        NEW.session_fingerprint,
        NEW.stage_id,
        NEW.deck_json,
        NEW.request_fingerprint,
        NEW.started_at,
        NEW.stamina_cost,
        NEW.event_group_id,
        NEW.event_point_delta,
        NEW.reward_user_exp,
        NEW.first_clear_reward_user_exp,
        NEW.reward_unit_exp,
        NEW.reward_skill_point,
        NEW.content_release_revision_id,
        NEW.growth_revision)
       IS DISTINCT FROM ROW(
        OLD.ticket_id,
        OLD.user_id,
        OLD.session_fingerprint,
        OLD.stage_id,
        OLD.deck_json,
        OLD.request_fingerprint,
        OLD.started_at,
        OLD.stamina_cost,
        OLD.event_group_id,
        OLD.event_point_delta,
        OLD.reward_user_exp,
        OLD.first_clear_reward_user_exp,
        OLD.reward_unit_exp,
        OLD.reward_skill_point,
        OLD.content_release_revision_id,
        OLD.growth_revision) THEN
        RAISE EXCEPTION 'battle ticket snapshot columns are immutable';
    END IF;

    RETURN NEW;
END;
$$;
