-- Keep source history intact; project only the amounts and counts used by live reads.
SET LOCAL lock_timeout = '5s';
LOCK TABLE player_asset_ledger, player_rescue_requests, player_rescue_rewarded_requests IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE mission_rescue_earned_totals (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE,
    earned_amount NUMERIC NOT NULL CHECK (earned_amount >= 0)
);
CREATE TABLE mission_contribution_hours (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    assortment_type INTEGER NOT NULL CHECK (assortment_type IN (1031,1032)),
    asset_id BIGINT NOT NULL,
    hour TIMESTAMPTZ NOT NULL,
    earned_amount NUMERIC NOT NULL CHECK (earned_amount >= 0),
    PRIMARY KEY(user_id,assortment_type,hour,asset_id)
);
CREATE INDEX mission_contribution_ledger_edges ON player_asset_ledger(user_id,assortment_type,created_at)
    INCLUDE(asset_id,delta,source_kind)
    WHERE delta > 0 AND ((assortment_type=1031 AND source_kind='specialized-event')
        OR (assortment_type=1032 AND source_kind IN ('specialized-event','specialized-mission')));

INSERT INTO mission_rescue_earned_totals
SELECT user_id,SUM(delta) FROM player_asset_ledger
WHERE delta>0 AND assortment_type=1040 AND asset_id=0 GROUP BY user_id;
INSERT INTO mission_contribution_hours
SELECT user_id,assortment_type,asset_id,date_bin('1 hour',created_at,'2000-01-01Z'),SUM(delta)
FROM player_asset_ledger WHERE delta>0 AND ((assortment_type=1031 AND source_kind='specialized-event')
    OR (assortment_type=1032 AND source_kind IN ('specialized-event','specialized-mission')))
GROUP BY user_id,assortment_type,asset_id,date_bin('1 hour',created_at,'2000-01-01Z');

CREATE FUNCTION record_mission_earned_amount() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='UPDATE' AND (OLD.user_id,OLD.assortment_type,OLD.asset_id,OLD.delta,OLD.source_kind,OLD.created_at)
        IS NOT DISTINCT FROM (NEW.user_id,NEW.assortment_type,NEW.asset_id,NEW.delta,NEW.source_kind,NEW.created_at)
        THEN RETURN NULL; END IF;
    IF TG_OP<>'INSERT' AND OLD.delta>0 THEN
        IF OLD.assortment_type=1040 AND OLD.asset_id=0 THEN
            UPDATE mission_rescue_earned_totals SET earned_amount=earned_amount-OLD.delta::numeric WHERE user_id=OLD.user_id;
            DELETE FROM mission_rescue_earned_totals WHERE user_id=OLD.user_id AND earned_amount=0;
        ELSIF (OLD.assortment_type=1031 AND OLD.source_kind='specialized-event') OR
            (OLD.assortment_type=1032 AND OLD.source_kind IN ('specialized-event','specialized-mission')) THEN
            UPDATE mission_contribution_hours SET earned_amount=earned_amount-OLD.delta::numeric
            WHERE user_id=OLD.user_id AND assortment_type=OLD.assortment_type AND asset_id=OLD.asset_id
                AND hour=date_bin('1 hour',OLD.created_at,'2000-01-01Z');
            DELETE FROM mission_contribution_hours WHERE user_id=OLD.user_id AND assortment_type=OLD.assortment_type
                AND asset_id=OLD.asset_id AND hour=date_bin('1 hour',OLD.created_at,'2000-01-01Z') AND earned_amount=0;
        END IF;
    END IF;
    IF TG_OP<>'DELETE' AND NEW.delta>0 THEN
        IF NEW.assortment_type=1040 AND NEW.asset_id=0 THEN
            INSERT INTO mission_rescue_earned_totals VALUES(NEW.user_id,NEW.delta::numeric)
            ON CONFLICT(user_id) DO UPDATE SET earned_amount=mission_rescue_earned_totals.earned_amount+EXCLUDED.earned_amount;
        ELSIF (NEW.assortment_type=1031 AND NEW.source_kind='specialized-event') OR
            (NEW.assortment_type=1032 AND NEW.source_kind IN ('specialized-event','specialized-mission')) THEN
            INSERT INTO mission_contribution_hours VALUES(NEW.user_id,NEW.assortment_type,NEW.asset_id,
                date_bin('1 hour',NEW.created_at,'2000-01-01Z'),NEW.delta::numeric)
            ON CONFLICT(user_id,assortment_type,hour,asset_id) DO UPDATE
                SET earned_amount=mission_contribution_hours.earned_amount+EXCLUDED.earned_amount;
        END IF;
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER record_mission_earned_amount AFTER INSERT OR UPDATE OR DELETE ON player_asset_ledger
FOR EACH ROW EXECUTE FUNCTION record_mission_earned_amount();

CREATE TABLE player_rescue_reward_stats (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE,
    reward_count BIGINT NOT NULL CHECK (reward_count >= 0),
    last_rewarded_at TIMESTAMPTZ NOT NULL
);
CREATE INDEX player_rescue_reward_stats_latest ON player_rescue_rewarded_requests(user_id,rewarded_at DESC,request_auth_id);
INSERT INTO player_rescue_reward_stats
SELECT user_id,COUNT(*),MAX(rewarded_at) FROM player_rescue_rewarded_requests GROUP BY user_id;

CREATE FUNCTION record_rescue_reward_stat() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='UPDATE' AND (OLD.user_id,OLD.rewarded_at) IS NOT DISTINCT FROM (NEW.user_id,NEW.rewarded_at)
        THEN RETURN NULL; END IF;
    IF TG_OP<>'INSERT' THEN
        UPDATE player_rescue_reward_stats SET reward_count=reward_count-1 WHERE user_id=OLD.user_id;
        DELETE FROM player_rescue_reward_stats WHERE user_id=OLD.user_id AND reward_count=0;
        -- A multi-row DELETE has already removed all source rows when AFTER
        -- triggers run. Keep the prior timestamp until the final decrement
        -- deletes the aggregate, rather than writing a transient NULL.
        UPDATE player_rescue_reward_stats SET last_rewarded_at=COALESCE((
            SELECT rewarded_at FROM player_rescue_rewarded_requests WHERE user_id=OLD.user_id
            ORDER BY rewarded_at DESC,request_auth_id LIMIT 1),last_rewarded_at)
        WHERE user_id=OLD.user_id AND last_rewarded_at=OLD.rewarded_at;
    END IF;
    IF TG_OP<>'DELETE' THEN
        INSERT INTO player_rescue_reward_stats VALUES(NEW.user_id,1,NEW.rewarded_at)
        ON CONFLICT(user_id) DO UPDATE SET reward_count=player_rescue_reward_stats.reward_count+1,
            last_rewarded_at=GREATEST(player_rescue_reward_stats.last_rewarded_at,EXCLUDED.last_rewarded_at);
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER record_rescue_reward_stat AFTER INSERT OR UPDATE OR DELETE ON player_rescue_rewarded_requests
FOR EACH ROW EXECUTE FUNCTION record_rescue_reward_stat();

-- The existing requested counters retain canceled requests. Also allow a
-- multi-row DELETE to drain a group whose latest source row is deleted first.
CREATE OR REPLACE FUNCTION record_rescue_request_stat() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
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
