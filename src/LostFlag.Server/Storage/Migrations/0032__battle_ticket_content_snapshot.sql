ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS content_release_revision_id UUID NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'fk_battle_tickets_content_release_revision'
          AND conrelid = 'battle_tickets'::regclass) THEN
        ALTER TABLE battle_tickets
            ADD CONSTRAINT fk_battle_tickets_content_release_revision
            FOREIGN KEY (content_release_revision_id)
            REFERENCES content_release_revisions(revision_id)
            ON DELETE RESTRICT;
    END IF;
END;
$$;

CREATE INDEX IF NOT EXISTS ix_battle_tickets_content_release_revision
    ON battle_tickets (content_release_revision_id)
    WHERE content_release_revision_id IS NOT NULL;

CREATE OR REPLACE FUNCTION validate_battle_ticket_content_release_insert()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF NEW.content_release_revision_id IS NOT NULL AND NOT EXISTS (
        SELECT 1
        FROM content_release_revisions AS release
        WHERE release.revision_id = NEW.content_release_revision_id
          AND release.content_state = 40) THEN
        RAISE EXCEPTION 'battle ticket content release must be published at start';
    END IF;

    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_battle_ticket_content_release_insert
    ON battle_tickets;
CREATE TRIGGER trg_battle_ticket_content_release_insert
BEFORE INSERT ON battle_tickets
FOR EACH ROW
EXECUTE FUNCTION validate_battle_ticket_content_release_insert();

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
        NEW.content_release_revision_id)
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
        OLD.content_release_revision_id) THEN
        RAISE EXCEPTION 'battle ticket snapshot columns are immutable';
    END IF;

    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_battle_ticket_snapshot_immutable
    ON battle_tickets;
CREATE TRIGGER trg_battle_ticket_snapshot_immutable
BEFORE UPDATE ON battle_tickets
FOR EACH ROW
EXECUTE FUNCTION enforce_battle_ticket_snapshot_immutable();
