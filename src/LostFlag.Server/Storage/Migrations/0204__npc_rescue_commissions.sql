SET LOCAL lock_timeout = '5s';

ALTER TABLE players ADD CONSTRAINT npc_requester_namespace_reserved
    CHECK (user_id NOT BETWEEN 1900000000 AND 1999999999);

-- System requesters have no login, tokens, inventory or player identity.
ALTER TABLE player_rescue_requests ALTER COLUMN requester_user_id DROP NOT NULL;
ALTER TABLE player_rescue_requests ADD COLUMN npc_user_id BIGINT;
ALTER TABLE player_rescue_requests ADD CONSTRAINT rescue_requester_kind CHECK (
    (requester_user_id IS NOT NULL AND npc_user_id IS NULL) OR
    (requester_user_id IS NULL AND npc_user_id IS NOT NULL AND npc_user_id BETWEEN 1900000000 AND 1999999999));

CREATE TABLE npc_rescue_batches (
    starts_at TIMESTAMPTZ PRIMARY KEY,
    refresh_at TIMESTAMPTZ NOT NULL CHECK (refresh_at > starts_at),
    catalog_revision TEXT NOT NULL,
    configured_count INTEGER NOT NULL CHECK (configured_count BETWEEN 1 AND 500),
    created_at TIMESTAMPTZ NOT NULL
);
CREATE TABLE npc_rescue_commissions (
    request_auth_id BIGINT PRIMARY KEY REFERENCES player_rescue_requests(auth_id),
    batch_starts_at TIMESTAMPTZ NOT NULL REFERENCES npc_rescue_batches(starts_at),
    ordinal INTEGER NOT NULL CHECK (ordinal BETWEEN 1 AND 500),
    npc_id TEXT NOT NULL,
    quality INTEGER NOT NULL CHECK (quality BETWEEN 1 AND 3),
    reward_point BIGINT NOT NULL CHECK (reward_point BETWEEN 1 AND 100000),
    expires_at TIMESTAMPTZ NOT NULL,
    lease_expires_at TIMESTAMPTZ,
    completed_by BIGINT REFERENCES players(user_id),
    completed_at TIMESTAMPTZ,
    UNIQUE(batch_starts_at,ordinal),
    CHECK ((completed_by IS NULL) = (completed_at IS NULL))
);
CREATE TABLE npc_rescue_successes (
    request_auth_id BIGINT PRIMARY KEY REFERENCES npc_rescue_commissions(request_auth_id),
    user_id BIGINT NOT NULL REFERENCES players(user_id),
    business_date DATE NOT NULL,
    ordinal INTEGER NOT NULL CHECK (ordinal BETWEEN 1 AND 3),
    reward_point BIGINT NOT NULL CHECK (reward_point BETWEEN 1 AND 100000),
    completed_at TIMESTAMPTZ NOT NULL,
    UNIQUE(user_id,business_date,ordinal)
);
CREATE INDEX npc_rescue_leases ON npc_rescue_commissions(lease_expires_at) WHERE completed_at IS NULL;

-- NPC requests do not contribute to human request statistics.
CREATE OR REPLACE FUNCTION record_rescue_request_stat() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='DELETE' THEN
        IF OLD.requester_user_id IS NULL THEN RETURN NULL; END IF;
    ELSIF NEW.requester_user_id IS NULL THEN RETURN NULL; END IF;
    IF TG_OP='UPDATE' AND (OLD.requester_user_id,OLD.target_event_id,OLD.target_battle_category,
        OLD.target_battle_id,OLD.target_battle_level,OLD.created_at) IS NOT DISTINCT FROM
        (NEW.requester_user_id,NEW.target_event_id,NEW.target_battle_category,
        NEW.target_battle_id,NEW.target_battle_level,NEW.created_at) THEN RETURN NULL; END IF;
    IF TG_OP<>'INSERT' THEN
        UPDATE player_rescue_request_stats SET request_count=request_count-1
        WHERE requester_user_id=OLD.requester_user_id AND target_event_id=OLD.target_event_id
            AND target_battle_category=OLD.target_battle_category AND target_battle_id=OLD.target_battle_id
            AND target_battle_level=OLD.target_battle_level;
        DELETE FROM player_rescue_request_stats WHERE requester_user_id=OLD.requester_user_id
            AND target_event_id=OLD.target_event_id AND target_battle_category=OLD.target_battle_category
            AND target_battle_id=OLD.target_battle_id AND target_battle_level=OLD.target_battle_level AND request_count=0;
        UPDATE player_rescue_request_stats SET last_created_at=COALESCE((
            SELECT created_at FROM player_rescue_requests WHERE requester_user_id=OLD.requester_user_id
                AND target_event_id=OLD.target_event_id AND target_battle_category=OLD.target_battle_category
                AND target_battle_id=OLD.target_battle_id AND target_battle_level=OLD.target_battle_level
            ORDER BY created_at DESC LIMIT 1),last_created_at)
        WHERE requester_user_id=OLD.requester_user_id AND target_event_id=OLD.target_event_id
            AND target_battle_category=OLD.target_battle_category AND target_battle_id=OLD.target_battle_id
            AND target_battle_level=OLD.target_battle_level AND last_created_at=OLD.created_at;
    END IF;
    IF TG_OP<>'DELETE' THEN
        INSERT INTO player_rescue_request_stats VALUES(NEW.requester_user_id,NEW.target_event_id,
            NEW.target_battle_category,NEW.target_battle_id,NEW.target_battle_level,1,NEW.created_at)
        ON CONFLICT(requester_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level)
        DO UPDATE SET request_count=player_rescue_request_stats.request_count+1,
            last_created_at=GREATEST(player_rescue_request_stats.last_created_at,EXCLUDED.last_created_at);
    END IF;
    RETURN NULL;
END $$;
