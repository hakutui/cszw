SET LOCAL lock_timeout = '5s';

-- Backfill and install the compatibility triggers under the same write fence.
-- History/reward receipts remain authoritative and are never rewritten.
LOCK TABLE mercenary_battle_uses, mercenary_expedition_uses, mercenary_gameplay_uses,
    player_raid_boss_battles, player_rescue_requests, player_ruin_battles,
    player_koikoi_matches IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE mercenary_directory_use_stats (
    borrower_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    owner_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mercenary_id INTEGER NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('normal','expedition','raid','ruin','totalwar')),
    -- Normal battles follow the selected auth; the other modes follow owner+slot.
    auth_id INTEGER NOT NULL,
    use_count BIGINT NOT NULL CHECK (use_count >= 0),
    last_used_at TIMESTAMPTZ,
    PRIMARY KEY (borrower_user_id,owner_user_id,mercenary_id,kind,auth_id)
);

INSERT INTO mercenary_directory_use_stats
SELECT borrower_user_id,owner_user_id,mercenary_id,'normal',auth_id,COUNT(*),NULL::timestamptz
FROM mercenary_battle_uses WHERE settled_at IS NOT NULL
GROUP BY borrower_user_id,owner_user_id,mercenary_id,auth_id
UNION ALL
SELECT borrower_user_id,owner_user_id,mercenary_id,'expedition',0,COUNT(*),MAX(started_at)
FROM mercenary_expedition_uses
GROUP BY borrower_user_id,owner_user_id,mercenary_id
UNION ALL
SELECT u.borrower_user_id,u.owner_user_id,u.mercenary_id,u.mode,0,COUNT(*),MAX(u.settled_at)
FROM mercenary_gameplay_uses u
WHERE u.settled_at IS NOT NULL AND (u.mode<>'raid' OR EXISTS(
    SELECT 1 FROM player_raid_boss_battles b WHERE b.battle_id=u.battle_id
        AND b.user_id=u.borrower_user_id AND b.outcome='finished'))
GROUP BY u.borrower_user_id,u.owner_user_id,u.mercenary_id,u.mode;

-- Forward writes only increment the compact rows. Indexed top-one lookups also
-- keep explicit history corrections/deletions exact without COUNT/MAX rescans.
CREATE INDEX mercenary_expedition_directory_last ON mercenary_expedition_uses
    (borrower_user_id,owner_user_id,mercenary_id,started_at DESC);
CREATE INDEX mercenary_gameplay_directory_last ON mercenary_gameplay_uses
    (borrower_user_id,owner_user_id,mercenary_id,mode,settled_at DESC)
    WHERE settled_at IS NOT NULL;
CREATE INDEX mercenary_gameplay_directory_raid ON mercenary_gameplay_uses(battle_id,borrower_user_id)
    WHERE mode='raid' AND settled_at IS NOT NULL;

CREATE FUNCTION change_mercenary_directory_stat(
    borrower BIGINT, owner_id BIGINT, slot INTEGER, use_kind TEXT, auth INTEGER,
    used_at TIMESTAMPTZ, delta INTEGER) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    IF delta > 0 THEN
        INSERT INTO mercenary_directory_use_stats VALUES(borrower,owner_id,slot,use_kind,auth,1,used_at)
        ON CONFLICT(borrower_user_id,owner_user_id,mercenary_id,kind,auth_id) DO UPDATE
        SET use_count=mercenary_directory_use_stats.use_count+1,
            last_used_at=GREATEST(mercenary_directory_use_stats.last_used_at,EXCLUDED.last_used_at);
    ELSE
        UPDATE mercenary_directory_use_stats SET use_count=use_count-1
        WHERE borrower_user_id=borrower AND owner_user_id=owner_id AND mercenary_id=slot
            AND kind=use_kind AND auth_id=auth;
        DELETE FROM mercenary_directory_use_stats WHERE borrower_user_id=borrower AND owner_user_id=owner_id
            AND mercenary_id=slot AND kind=use_kind AND auth_id=auth AND use_count=0;
        IF use_kind='expedition' THEN
            UPDATE mercenary_directory_use_stats SET last_used_at=(
                SELECT started_at FROM mercenary_expedition_uses WHERE borrower_user_id=borrower
                    AND owner_user_id=owner_id AND mercenary_id=slot ORDER BY started_at DESC LIMIT 1)
            WHERE borrower_user_id=borrower AND owner_user_id=owner_id AND mercenary_id=slot
                AND kind=use_kind AND auth_id=auth AND last_used_at=used_at;
        ELSIF use_kind<>'normal' THEN
            UPDATE mercenary_directory_use_stats SET last_used_at=(
                SELECT u.settled_at FROM mercenary_gameplay_uses u WHERE u.borrower_user_id=borrower
                    AND u.owner_user_id=owner_id AND u.mercenary_id=slot AND u.mode=use_kind
                    AND u.settled_at IS NOT NULL AND (u.mode<>'raid' OR EXISTS(
                        SELECT 1 FROM player_raid_boss_battles b WHERE b.battle_id=u.battle_id
                            AND b.user_id=u.borrower_user_id AND b.outcome='finished'))
                ORDER BY u.settled_at DESC LIMIT 1)
            WHERE borrower_user_id=borrower AND owner_user_id=owner_id AND mercenary_id=slot
                AND kind=use_kind AND auth_id=auth AND last_used_at=used_at;
        END IF;
    END IF;
END;
$$;

CREATE FUNCTION record_mercenary_directory_use() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    old_kind TEXT; new_kind TEXT; old_auth INTEGER := 0; new_auth INTEGER := 0;
    old_used TIMESTAMPTZ; new_used TIMESTAMPTZ;
    old_eligible BOOLEAN := false; new_eligible BOOLEAN := false;
BEGIN
    IF TG_OP<>'INSERT' THEN
        old_kind := TG_ARGV[0];
        IF old_kind='expedition' THEN
            old_eligible := true; old_used := OLD.started_at;
        ELSE
            old_eligible := OLD.settled_at IS NOT NULL;
            IF old_kind='normal' THEN old_auth := OLD.auth_id;
            ELSE
                old_kind := OLD.mode; old_used := OLD.settled_at;
                IF old_kind='raid' THEN
                    old_eligible := old_eligible AND EXISTS(SELECT 1 FROM player_raid_boss_battles b
                        WHERE b.battle_id=OLD.battle_id AND b.user_id=OLD.borrower_user_id AND b.outcome='finished');
                END IF;
            END IF;
        END IF;
    END IF;
    IF TG_OP<>'DELETE' THEN
        new_kind := TG_ARGV[0];
        IF new_kind='expedition' THEN
            new_eligible := true; new_used := NEW.started_at;
        ELSE
            new_eligible := NEW.settled_at IS NOT NULL;
            IF new_kind='normal' THEN new_auth := NEW.auth_id;
            ELSE
                new_kind := NEW.mode; new_used := NEW.settled_at;
                IF new_kind='raid' THEN
                    new_eligible := new_eligible AND EXISTS(SELECT 1 FROM player_raid_boss_battles b
                        WHERE b.battle_id=NEW.battle_id AND b.user_id=NEW.borrower_user_id AND b.outcome='finished');
                END IF;
            END IF;
        END IF;
    END IF;
    IF TG_OP='UPDATE' AND
        (OLD.borrower_user_id,OLD.owner_user_id,OLD.mercenary_id,old_kind,old_auth,old_used,old_eligible)
        IS NOT DISTINCT FROM
        (NEW.borrower_user_id,NEW.owner_user_id,NEW.mercenary_id,new_kind,new_auth,new_used,new_eligible) THEN
        RETURN NULL;
    END IF;
    IF old_eligible THEN PERFORM change_mercenary_directory_stat(
        OLD.borrower_user_id,OLD.owner_user_id,OLD.mercenary_id,old_kind,old_auth,old_used,-1); END IF;
    IF new_eligible THEN PERFORM change_mercenary_directory_stat(
        NEW.borrower_user_id,NEW.owner_user_id,NEW.mercenary_id,new_kind,new_auth,new_used,1); END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER record_mercenary_directory_normal
AFTER INSERT OR UPDATE OF borrower_user_id,owner_user_id,mercenary_id,auth_id,settled_at OR DELETE
ON mercenary_battle_uses FOR EACH ROW EXECUTE FUNCTION record_mercenary_directory_use('normal');
CREATE TRIGGER record_mercenary_directory_expedition
AFTER INSERT OR UPDATE OF borrower_user_id,owner_user_id,mercenary_id,started_at OR DELETE
ON mercenary_expedition_uses FOR EACH ROW EXECUTE FUNCTION record_mercenary_directory_use('expedition');
CREATE TRIGGER record_mercenary_directory_gameplay
AFTER INSERT OR UPDATE OF borrower_user_id,owner_user_id,mercenary_id,mode,battle_id,settled_at OR DELETE
ON mercenary_gameplay_uses FOR EACH ROW EXECUTE FUNCTION record_mercenary_directory_use('gameplay');

-- Raid settlement writes the use BEFORE outcome='finished'. Either write order,
-- legacy server recovery and repeated outcome writes must produce exactly one use.
CREATE FUNCTION record_mercenary_directory_raid_outcome() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE u RECORD;
BEGIN
    IF TG_OP='UPDATE' AND (OLD.battle_id,OLD.user_id,OLD.outcome)
        IS NOT DISTINCT FROM (NEW.battle_id,NEW.user_id,NEW.outcome) THEN RETURN NULL; END IF;
    IF TG_OP<>'INSERT' AND OLD.outcome='finished' THEN
        FOR u IN SELECT * FROM mercenary_gameplay_uses WHERE mode='raid' AND battle_id=OLD.battle_id
            AND borrower_user_id=OLD.user_id AND settled_at IS NOT NULL ORDER BY owner_user_id,mercenary_id
        LOOP PERFORM change_mercenary_directory_stat(u.borrower_user_id,u.owner_user_id,u.mercenary_id,
            'raid',0,u.settled_at,-1); END LOOP;
    END IF;
    IF TG_OP<>'DELETE' AND NEW.outcome='finished' THEN
        FOR u IN SELECT * FROM mercenary_gameplay_uses WHERE mode='raid' AND battle_id=NEW.battle_id
            AND borrower_user_id=NEW.user_id AND settled_at IS NOT NULL ORDER BY owner_user_id,mercenary_id
        LOOP PERFORM change_mercenary_directory_stat(u.borrower_user_id,u.owner_user_id,u.mercenary_id,
            'raid',0,u.settled_at,1); END LOOP;
    END IF;
    RETURN NULL;
END;
$$;
CREATE TRIGGER record_mercenary_directory_raid_outcome
AFTER INSERT OR UPDATE OF battle_id,user_id,outcome OR DELETE ON player_raid_boss_battles
FOR EACH ROW EXECUTE FUNCTION record_mercenary_directory_raid_outcome();

CREATE TABLE player_rescue_request_stats (
    requester_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    target_event_id INTEGER NOT NULL,
    target_battle_category INTEGER NOT NULL,
    target_battle_id INTEGER NOT NULL,
    target_battle_level INTEGER NOT NULL,
    request_count BIGINT NOT NULL CHECK (request_count >= 0),
    last_created_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(requester_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level)
);
INSERT INTO player_rescue_request_stats
SELECT requester_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level,
    COUNT(*),MAX(created_at) FROM player_rescue_requests
GROUP BY requester_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level;
CREATE INDEX player_rescue_request_stats_last ON player_rescue_requests
    (requester_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level,created_at DESC);

CREATE FUNCTION record_rescue_request_stat() RETURNS trigger LANGUAGE plpgsql AS $$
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
        UPDATE player_rescue_request_stats SET last_created_at=(
            SELECT created_at FROM player_rescue_requests WHERE requester_user_id=OLD.requester_user_id
                AND target_event_id=OLD.target_event_id AND target_battle_category=OLD.target_battle_category
                AND target_battle_id=OLD.target_battle_id AND target_battle_level=OLD.target_battle_level
            ORDER BY created_at DESC LIMIT 1)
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
END;
$$;
CREATE TRIGGER record_rescue_request_stat
AFTER INSERT OR UPDATE OF requester_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level,created_at OR DELETE
ON player_rescue_requests FOR EACH ROW EXECUTE FUNCTION record_rescue_request_stat();

-- The old union always included each victorious target level, even with an empty
-- explicit array. Do not replace this set with max_level or array-only claims.
CREATE TABLE player_ruin_first_reward_claims (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    ruin_id INTEGER NOT NULL,
    ruin_level INTEGER NOT NULL,
    PRIMARY KEY(user_id,ruin_id,ruin_level)
);
INSERT INTO player_ruin_first_reward_claims
SELECT user_id,ruin_id,ruin_level FROM player_ruin_battles WHERE result_type=1
UNION
SELECT b.user_id,b.ruin_id,rewarded.level::integer FROM player_ruin_battles b
CROSS JOIN LATERAL jsonb_array_elements_text(COALESCE(b.snapshot->'first_reward_levels','[]'::jsonb)) rewarded(level)
WHERE b.result_type=1;
CREATE FUNCTION record_ruin_first_reward_claims() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO player_ruin_first_reward_claims
    SELECT NEW.user_id,NEW.ruin_id,NEW.ruin_level
    UNION
    SELECT NEW.user_id,NEW.ruin_id,rewarded.level::integer FROM jsonb_array_elements_text(
        COALESCE(NEW.snapshot->'first_reward_levels','[]'::jsonb)) rewarded(level)
    ON CONFLICT DO NOTHING;
    RETURN NULL;
END;
$$;
CREATE TRIGGER record_ruin_first_reward_claims
AFTER INSERT OR UPDATE OF user_id,ruin_id,ruin_level,result_type,snapshot ON player_ruin_battles
FOR EACH ROW WHEN (NEW.result_type=1) EXECUTE FUNCTION record_ruin_first_reward_claims();

CREATE TABLE player_koikoi_mission_stats (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    minigame_koikoi_unit_id INTEGER NOT NULL,
    win_count BIGINT NOT NULL CHECK (win_count >= 0),
    best_winning_point INTEGER,
    PRIMARY KEY(user_id,minigame_koikoi_unit_id)
);
INSERT INTO player_koikoi_mission_stats
SELECT user_id,minigame_koikoi_unit_id,COUNT(*),MAX(CASE WHEN economy_version=2 THEN winning_point ELSE point_user+30 END)
FROM player_koikoi_matches WHERE outcome='finished' AND point_user IS NOT NULL
    AND point_rival IS NOT NULL AND point_user>point_rival GROUP BY user_id,minigame_koikoi_unit_id;
CREATE TABLE player_koikoi_mission_yaku_stats (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    minigame_koikoi_unit_id INTEGER NOT NULL,
    yaku_id INTEGER NOT NULL,
    match_count BIGINT NOT NULL CHECK (match_count >= 0),
    PRIMARY KEY(user_id,minigame_koikoi_unit_id,yaku_id)
);
INSERT INTO player_koikoi_mission_yaku_stats
SELECT m.user_id,m.minigame_koikoi_unit_id,y.yaku_id,COUNT(*) FROM player_koikoi_matches m
CROSS JOIN LATERAL (SELECT DISTINCT unnest(m.mission_yaku_ids) AS yaku_id) y
WHERE m.outcome='finished' GROUP BY m.user_id,m.minigame_koikoi_unit_id,y.yaku_id;
CREATE INDEX player_koikoi_mission_best ON player_koikoi_matches
    (user_id,minigame_koikoi_unit_id,(CASE WHEN economy_version=2 THEN winning_point ELSE point_user+30 END) DESC NULLS LAST)
    WHERE outcome='finished' AND point_user IS NOT NULL AND point_rival IS NOT NULL AND point_user>point_rival;

CREATE FUNCTION record_koikoi_mission_stat() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE y INTEGER;
BEGIN
    IF TG_OP='UPDATE' AND (OLD.user_id,OLD.minigame_koikoi_unit_id,OLD.outcome,OLD.point_user,
        OLD.point_rival,OLD.economy_version,OLD.winning_point,OLD.mission_yaku_ids) IS NOT DISTINCT FROM
        (NEW.user_id,NEW.minigame_koikoi_unit_id,NEW.outcome,NEW.point_user,
        NEW.point_rival,NEW.economy_version,NEW.winning_point,NEW.mission_yaku_ids) THEN RETURN NULL; END IF;
    IF TG_OP<>'INSERT' AND OLD.outcome='finished' THEN
        IF OLD.point_user>OLD.point_rival THEN
            UPDATE player_koikoi_mission_stats SET win_count=win_count-1
            WHERE user_id=OLD.user_id AND minigame_koikoi_unit_id=OLD.minigame_koikoi_unit_id;
            DELETE FROM player_koikoi_mission_stats WHERE user_id=OLD.user_id
                AND minigame_koikoi_unit_id=OLD.minigame_koikoi_unit_id AND win_count=0;
            UPDATE player_koikoi_mission_stats SET best_winning_point=(
                SELECT CASE WHEN economy_version=2 THEN winning_point ELSE point_user+30 END
                FROM player_koikoi_matches WHERE user_id=OLD.user_id AND minigame_koikoi_unit_id=OLD.minigame_koikoi_unit_id
                    AND outcome='finished' AND point_user IS NOT NULL AND point_rival IS NOT NULL AND point_user>point_rival
                ORDER BY (CASE WHEN economy_version=2 THEN winning_point ELSE point_user+30 END) DESC NULLS LAST LIMIT 1)
            WHERE user_id=OLD.user_id AND minigame_koikoi_unit_id=OLD.minigame_koikoi_unit_id;
        END IF;
        FOR y IN SELECT DISTINCT unnest(OLD.mission_yaku_ids) LOOP
            UPDATE player_koikoi_mission_yaku_stats SET match_count=match_count-1
            WHERE user_id=OLD.user_id AND minigame_koikoi_unit_id=OLD.minigame_koikoi_unit_id AND yaku_id=y;
            DELETE FROM player_koikoi_mission_yaku_stats WHERE user_id=OLD.user_id
                AND minigame_koikoi_unit_id=OLD.minigame_koikoi_unit_id AND yaku_id=y AND match_count=0;
        END LOOP;
    END IF;
    IF TG_OP<>'DELETE' AND NEW.outcome='finished' THEN
        IF NEW.point_user>NEW.point_rival THEN
            INSERT INTO player_koikoi_mission_stats VALUES(NEW.user_id,NEW.minigame_koikoi_unit_id,1,
                CASE WHEN NEW.economy_version=2 THEN NEW.winning_point ELSE NEW.point_user+30 END)
            ON CONFLICT(user_id,minigame_koikoi_unit_id) DO UPDATE SET win_count=player_koikoi_mission_stats.win_count+1,
                best_winning_point=GREATEST(player_koikoi_mission_stats.best_winning_point,EXCLUDED.best_winning_point);
        END IF;
        FOR y IN SELECT DISTINCT unnest(NEW.mission_yaku_ids) LOOP
            INSERT INTO player_koikoi_mission_yaku_stats VALUES(NEW.user_id,NEW.minigame_koikoi_unit_id,y,1)
            ON CONFLICT(user_id,minigame_koikoi_unit_id,yaku_id) DO UPDATE
            SET match_count=player_koikoi_mission_yaku_stats.match_count+1;
        END LOOP;
    END IF;
    RETURN NULL;
END;
$$;
CREATE TRIGGER record_koikoi_mission_stat
AFTER INSERT OR UPDATE OF user_id,minigame_koikoi_unit_id,outcome,point_user,point_rival,economy_version,winning_point,mission_yaku_ids OR DELETE
ON player_koikoi_matches FOR EACH ROW EXECUTE FUNCTION record_koikoi_mission_stat();
