SET LOCAL lock_timeout = '5s';
LOCK TABLE battle_tickets,player_totalwar_battles,player_ruin_battles,player_raid_boss_battles,
    player_ruin_reward_cycle_history,player_totalwar_mission_commits,player_operations IN SHARE ROW EXCLUSIVE MODE;

-- Durable read projections. Authoritative battle/operation receipts are retained.
-- Triggers also maintain these projections when running a schema-compatible recovery DLL.
CREATE TABLE featured_victory_facts (
    source_kind text NOT NULL, source_id text NOT NULL,
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    unit_id integer NOT NULL, completed_at timestamptz NOT NULL, victory_count bigint NOT NULL,
    PRIMARY KEY(source_kind,source_id,unit_id)
);
CREATE INDEX featured_victory_facts_window ON featured_victory_facts(user_id,completed_at) INCLUDE(unit_id,victory_count);
CREATE TABLE featured_victory_hours (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    unit_id integer NOT NULL, hour timestamptz NOT NULL, victory_count bigint NOT NULL,
    PRIMARY KEY(user_id,hour,unit_id)
);
CREATE FUNCTION project_featured_victory_hour() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP <> 'INSERT' THEN
        UPDATE featured_victory_hours SET victory_count=victory_count-OLD.victory_count
        WHERE user_id=OLD.user_id AND unit_id=OLD.unit_id AND hour=date_bin('1 hour',OLD.completed_at,'2000-01-01Z');
    END IF;
    IF TG_OP <> 'DELETE' THEN
        INSERT INTO featured_victory_hours VALUES(NEW.user_id,NEW.unit_id,date_bin('1 hour',NEW.completed_at,'2000-01-01Z'),NEW.victory_count)
        ON CONFLICT(user_id,hour,unit_id) DO UPDATE SET victory_count=featured_victory_hours.victory_count+EXCLUDED.victory_count;
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER project_featured_victory_hour AFTER INSERT OR UPDATE OR DELETE ON featured_victory_facts
FOR EACH ROW EXECUTE FUNCTION project_featured_victory_hour();

CREATE FUNCTION project_featured_battle() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE kind text; identity text; roster jsonb; at_time timestamptz; valid boolean;
BEGIN
    IF TG_TABLE_NAME='battle_tickets' THEN
        kind='ordinary'; identity=NEW.ticket_id::text; at_time=NEW.completed_at;
        valid=NEW.state='completed' AND NEW.completed_request_fingerprint IS NOT NULL AND at_time IS NOT NULL;
        roster=CASE WHEN jsonb_typeof(NEW.deck_json)='array' THEN NEW.deck_json ELSE '[]'::jsonb END;
    ELSIF TG_TABLE_NAME='player_totalwar_battles' THEN
        kind='totalwar'; identity=NEW.battle_id::text; at_time=NEW.completed_at;
        valid=NEW.outcome='finished' AND at_time IS NOT NULL; roster=NEW.deck_json->'positions';
    ELSE
        kind='ruin'; identity=NEW.ticket_id::text; at_time=NEW.completed_at;
        valid=NEW.result_type=1 AND at_time IS NOT NULL; roster=NEW.snapshot->'units';
    END IF;
    DELETE FROM featured_victory_facts WHERE source_kind=kind AND source_id=identity;
    IF valid THEN
        INSERT INTO featured_victory_facts
        SELECT kind,identity,NEW.user_id,unit_id,at_time,1 FROM (
            SELECT DISTINCT (p->>CASE WHEN kind='ordinary' THEN 'UnitId' ELSE 'unit_id' END)::int unit_id
            FROM jsonb_array_elements(roster) p
            WHERE kind<>'ordinary' OR p->>'Mercenary' IS NULL
        ) units WHERE unit_id>0;
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER project_featured_ordinary AFTER INSERT OR UPDATE OF state,completed_at,completed_request_fingerprint,deck_json ON battle_tickets
FOR EACH ROW EXECUTE FUNCTION project_featured_battle();
CREATE TRIGGER project_featured_totalwar AFTER INSERT OR UPDATE OF outcome,completed_at,deck_json ON player_totalwar_battles
FOR EACH ROW EXECUTE FUNCTION project_featured_battle();
CREATE TRIGGER project_featured_ruin AFTER INSERT OR UPDATE OF result_type,completed_at,snapshot ON player_ruin_battles
FOR EACH ROW EXECUTE FUNCTION project_featured_battle();

ALTER TABLE featured_victory_facts DISABLE TRIGGER project_featured_victory_hour;
INSERT INTO featured_victory_facts
SELECT 'ordinary',b.ticket_id::text,b.user_id,u.unit_id,b.completed_at,1
FROM battle_tickets b CROSS JOIN LATERAL (
    SELECT DISTINCT (p->>'UnitId')::int unit_id FROM jsonb_array_elements(
        CASE WHEN jsonb_typeof(b.deck_json)='array' THEN b.deck_json ELSE '[]'::jsonb END) p
    WHERE p->>'Mercenary' IS NULL AND (p->>'UnitId')::int>0
) u WHERE b.state='completed' AND b.completed_request_fingerprint IS NOT NULL AND b.completed_at IS NOT NULL;
INSERT INTO featured_victory_facts
SELECT 'totalwar',b.battle_id::text,b.user_id,u.unit_id,b.completed_at,1
FROM player_totalwar_battles b CROSS JOIN LATERAL (
    SELECT DISTINCT (p->>'unit_id')::int unit_id FROM jsonb_array_elements(b.deck_json->'positions') p WHERE (p->>'unit_id')::int>0
) u WHERE b.outcome='finished' AND b.completed_at IS NOT NULL;
INSERT INTO featured_victory_facts
SELECT 'ruin',b.ticket_id::text,b.user_id,u.unit_id,b.completed_at,1
FROM player_ruin_battles b CROSS JOIN LATERAL (
    SELECT DISTINCT (p->>'unit_id')::int unit_id FROM jsonb_array_elements(b.snapshot->'units') p WHERE (p->>'unit_id')::int>0
) u WHERE b.result_type=1 AND b.completed_at IS NOT NULL;

INSERT INTO featured_victory_hours SELECT user_id,unit_id,date_bin('1 hour',completed_at,'2000-01-01Z'),SUM(victory_count)
FROM featured_victory_facts GROUP BY user_id,unit_id,date_bin('1 hour',completed_at,'2000-01-01Z');
ALTER TABLE featured_victory_facts ENABLE TRIGGER project_featured_victory_hour;

CREATE TABLE raid_ranking_facts (
    battle_id uuid PRIMARY KEY, user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    raid_id integer NOT NULL, raid_level integer NOT NULL, completed_at timestamptz NOT NULL
);
CREATE INDEX raid_ranking_facts_best ON raid_ranking_facts(user_id,raid_id,raid_level DESC,completed_at,battle_id);
CREATE INDEX raid_ranking_facts_last ON raid_ranking_facts(user_id,raid_id,completed_at DESC);
CREATE TABLE raid_ranking_players (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE, raid_id integer NOT NULL,
    max_level integer NOT NULL, win_count bigint NOT NULL, achieved_at timestamptz NOT NULL,
    best_battle_id uuid NOT NULL, last_win timestamptz NOT NULL, PRIMARY KEY(raid_id,user_id)
);
CREATE TABLE raid_victory_hours (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    raid_id integer NOT NULL, raid_level integer NOT NULL, hour timestamptz NOT NULL, win_count bigint NOT NULL,
    PRIMARY KEY(user_id,raid_id,hour,raid_level)
);
CREATE FUNCTION project_raid_ranking_fact() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE delta bigint; r raid_ranking_facts; best raid_ranking_facts; last_at timestamptz;
BEGIN
    r=CASE WHEN TG_OP='DELETE' THEN OLD ELSE NEW END;
    delta=CASE WHEN TG_OP='DELETE' THEN -1 ELSE 1 END;
    INSERT INTO raid_victory_hours VALUES(r.user_id,r.raid_id,r.raid_level,date_bin('1 hour',r.completed_at,'2000-01-01Z'),delta)
    ON CONFLICT(user_id,raid_id,hour,raid_level) DO UPDATE SET win_count=raid_victory_hours.win_count+EXCLUDED.win_count;
    SELECT * INTO best FROM raid_ranking_facts WHERE user_id=r.user_id AND raid_id=r.raid_id
        ORDER BY raid_level DESC,completed_at,battle_id LIMIT 1;
    IF NOT FOUND THEN
        DELETE FROM raid_ranking_players WHERE raid_id=r.raid_id AND user_id=r.user_id;
    ELSE
        SELECT completed_at INTO last_at FROM raid_ranking_facts WHERE user_id=r.user_id AND raid_id=r.raid_id ORDER BY completed_at DESC LIMIT 1;
        INSERT INTO raid_ranking_players VALUES(r.user_id,r.raid_id,best.raid_level,delta,best.completed_at,best.battle_id,last_at)
        ON CONFLICT(raid_id,user_id) DO UPDATE SET max_level=EXCLUDED.max_level,
            win_count=raid_ranking_players.win_count+delta,achieved_at=EXCLUDED.achieved_at,
            best_battle_id=EXCLUDED.best_battle_id,last_win=EXCLUDED.last_win;
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER project_raid_ranking_fact AFTER INSERT OR DELETE ON raid_ranking_facts FOR EACH ROW EXECUTE FUNCTION project_raid_ranking_fact();
CREATE FUNCTION project_raid_ranking_battle() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP='UPDATE' AND (OLD.user_id,OLD.raid_id,OLD.raid_level,OLD.completed_at,OLD.outcome)
        IS NOT DISTINCT FROM (NEW.user_id,NEW.raid_id,NEW.raid_level,NEW.completed_at,NEW.outcome) THEN RETURN NULL; END IF;
    DELETE FROM raid_ranking_facts WHERE battle_id=NEW.battle_id;
    IF NEW.outcome='finished' AND NEW.completed_at IS NOT NULL THEN
        INSERT INTO raid_ranking_facts VALUES(NEW.battle_id,NEW.user_id,NEW.raid_id,NEW.raid_level,NEW.completed_at);
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER project_raid_ranking_battle AFTER INSERT OR UPDATE OF raid_level,completed_at,outcome ON player_raid_boss_battles
FOR EACH ROW EXECUTE FUNCTION project_raid_ranking_battle();
-- Bulk seed first, then aggregate once; avoid a best-row lookup per old battle.
ALTER TABLE raid_ranking_facts DISABLE TRIGGER project_raid_ranking_fact;
INSERT INTO raid_ranking_facts SELECT battle_id,user_id,raid_id,raid_level,completed_at FROM player_raid_boss_battles
WHERE outcome='finished' AND completed_at IS NOT NULL;
INSERT INTO raid_victory_hours SELECT user_id,raid_id,raid_level,date_bin('1 hour',completed_at,'2000-01-01Z'),COUNT(*)
FROM raid_ranking_facts GROUP BY user_id,raid_id,raid_level,date_bin('1 hour',completed_at,'2000-01-01Z');
INSERT INTO raid_ranking_players
SELECT b.user_id,b.raid_id,b.raid_level,t.wins,b.completed_at,b.battle_id,t.last_win FROM (
    SELECT DISTINCT ON(user_id,raid_id) * FROM raid_ranking_facts ORDER BY user_id,raid_id,raid_level DESC,completed_at,battle_id
) b JOIN (SELECT user_id,raid_id,COUNT(*) wins,MAX(completed_at) last_win FROM raid_ranking_facts GROUP BY user_id,raid_id) t USING(user_id,raid_id);
ALTER TABLE raid_ranking_facts ENABLE TRIGGER project_raid_ranking_fact;

CREATE TABLE ruin_mission_levels (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE, ruin_id integer NOT NULL,
    max_level integer NOT NULL, PRIMARY KEY(user_id,ruin_id)
);
INSERT INTO ruin_mission_levels SELECT user_id,ruin_id,MAX(ruin_level) FROM player_ruin_battles WHERE result_type=1 GROUP BY user_id,ruin_id;
CREATE FUNCTION project_ruin_mission_level() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.result_type=1 THEN
        INSERT INTO ruin_mission_levels VALUES(NEW.user_id,NEW.ruin_id,NEW.ruin_level)
        ON CONFLICT(user_id,ruin_id) DO UPDATE SET max_level=GREATEST(ruin_mission_levels.max_level,EXCLUDED.max_level);
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER project_ruin_mission_level AFTER INSERT OR UPDATE OF result_type ON player_ruin_battles FOR EACH ROW EXECUTE FUNCTION project_ruin_mission_level();

CREATE TABLE ruin_mission_cycles (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE, ruin_id integer NOT NULL,
    ruin_level integer NOT NULL, cycle_count bigint NOT NULL, PRIMARY KEY(user_id,ruin_id,ruin_level)
);
CREATE TABLE ruin_mission_cycle_hours (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE, ruin_id integer NOT NULL,
    ruin_level integer NOT NULL, hour timestamptz NOT NULL, cycle_count bigint NOT NULL, PRIMARY KEY(user_id,hour,ruin_id,ruin_level)
);
INSERT INTO ruin_mission_cycles SELECT user_id,ruin_id,COALESCE(ruin_level,0),SUM(cycles) FROM player_ruin_reward_cycle_history GROUP BY user_id,ruin_id,COALESCE(ruin_level,0);
INSERT INTO ruin_mission_cycle_hours SELECT user_id,ruin_id,COALESCE(ruin_level,0),date_bin('1 hour',claimed_at,'2000-01-01Z'),SUM(cycles)
FROM player_ruin_reward_cycle_history WHERE claimed_at IS NOT NULL GROUP BY user_id,ruin_id,COALESCE(ruin_level,0),date_bin('1 hour',claimed_at,'2000-01-01Z');
CREATE FUNCTION project_ruin_mission_cycle() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP<>'INSERT' THEN
        UPDATE ruin_mission_cycles SET cycle_count=cycle_count-OLD.cycles
        WHERE user_id=OLD.user_id AND ruin_id=OLD.ruin_id AND ruin_level=COALESCE(OLD.ruin_level,0);
        DELETE FROM ruin_mission_cycles WHERE user_id=OLD.user_id AND ruin_id=OLD.ruin_id
            AND ruin_level=COALESCE(OLD.ruin_level,0) AND cycle_count=0;
        IF OLD.claimed_at IS NOT NULL THEN
            UPDATE ruin_mission_cycle_hours SET cycle_count=cycle_count-OLD.cycles
            WHERE user_id=OLD.user_id AND ruin_id=OLD.ruin_id AND ruin_level=COALESCE(OLD.ruin_level,0)
                AND hour=date_bin('1 hour',OLD.claimed_at,'2000-01-01Z');
            DELETE FROM ruin_mission_cycle_hours WHERE user_id=OLD.user_id AND ruin_id=OLD.ruin_id
                AND ruin_level=COALESCE(OLD.ruin_level,0) AND hour=date_bin('1 hour',OLD.claimed_at,'2000-01-01Z') AND cycle_count=0;
        END IF;
    END IF;
    IF TG_OP<>'DELETE' THEN
        INSERT INTO ruin_mission_cycles VALUES(NEW.user_id,NEW.ruin_id,COALESCE(NEW.ruin_level,0),NEW.cycles)
        ON CONFLICT(user_id,ruin_id,ruin_level) DO UPDATE SET cycle_count=ruin_mission_cycles.cycle_count+EXCLUDED.cycle_count;
        IF NEW.claimed_at IS NOT NULL THEN
            INSERT INTO ruin_mission_cycle_hours VALUES(NEW.user_id,NEW.ruin_id,COALESCE(NEW.ruin_level,0),date_bin('1 hour',NEW.claimed_at,'2000-01-01Z'),NEW.cycles)
            ON CONFLICT(user_id,hour,ruin_id,ruin_level) DO UPDATE SET cycle_count=ruin_mission_cycle_hours.cycle_count+EXCLUDED.cycle_count;
        END IF;
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER project_ruin_mission_cycle AFTER INSERT OR UPDATE OR DELETE ON player_ruin_reward_cycle_history FOR EACH ROW EXECUTE FUNCTION project_ruin_mission_cycle();

CREATE TABLE totalwar_mission_hours (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE, totalwar_id integer NOT NULL,
    hour timestamptz NOT NULL, commit_count bigint NOT NULL, best_score numeric NOT NULL,
    PRIMARY KEY(user_id,totalwar_id,hour)
);
INSERT INTO totalwar_mission_hours SELECT user_id,totalwar_id,date_bin('1 hour',committed_at,'2000-01-01Z'),SUM(commit_count),MAX(single_score)
FROM player_totalwar_mission_commits GROUP BY user_id,totalwar_id,date_bin('1 hour',committed_at,'2000-01-01Z');

-- Only pointers to ranking snapshots are duplicated, not their large JSON payloads.
CREATE TABLE totalwar_ranking_facts (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id integer NOT NULL, phase integer NOT NULL, include_prior boolean NOT NULL,
    commit_key text NOT NULL, score numeric, completed_at timestamptz NOT NULL,
    battle_id uuid, operation_id text, tie_key text NOT NULL,
    PRIMARY KEY(user_id,totalwar_id,phase,include_prior,commit_key)
);
CREATE INDEX totalwar_ranking_facts_best ON totalwar_ranking_facts(user_id,totalwar_id,phase,include_prior,score DESC,completed_at,tie_key);
CREATE TABLE totalwar_ranking_best (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id integer NOT NULL, phase integer NOT NULL, include_prior boolean NOT NULL,
    score numeric, completed_at timestamptz NOT NULL, battle_id uuid, operation_id text,
    PRIMARY KEY(totalwar_id,phase,include_prior,user_id)
);
CREATE TABLE totalwar_ranking_totals (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id integer NOT NULL, phase integer NOT NULL, score numeric NOT NULL,
    updated_at timestamptz NOT NULL, PRIMARY KEY(totalwar_id,phase,user_id)
);
CREATE TABLE totalwar_ranking_score_facts (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE, operation_id text NOT NULL,
    totalwar_id integer NOT NULL, phase integer, score numeric NOT NULL, committed_at timestamptz NOT NULL,
    PRIMARY KEY(user_id,operation_id)
);
CREATE FUNCTION project_totalwar_best() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE r totalwar_ranking_facts;
BEGIN
    SELECT * INTO r FROM totalwar_ranking_facts WHERE user_id=NEW.user_id AND totalwar_id=NEW.totalwar_id
        AND phase=NEW.phase AND include_prior=NEW.include_prior ORDER BY score DESC,completed_at,tie_key LIMIT 1;
    INSERT INTO totalwar_ranking_best VALUES(r.user_id,r.totalwar_id,r.phase,r.include_prior,r.score,r.completed_at,r.battle_id,r.operation_id)
    ON CONFLICT(totalwar_id,phase,include_prior,user_id) DO UPDATE SET score=EXCLUDED.score,
        completed_at=EXCLUDED.completed_at,battle_id=EXCLUDED.battle_id,operation_id=EXCLUDED.operation_id;
    RETURN NULL;
END $$;
CREATE TRIGGER project_totalwar_best AFTER INSERT OR UPDATE ON totalwar_ranking_facts FOR EACH ROW EXECUTE FUNCTION project_totalwar_best();
CREATE FUNCTION save_totalwar_ranking_candidate(u bigint,e integer,p integer,k text,s numeric,at_time timestamptz,b uuid,o text,tie text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE scope integer;
BEGIN
    FOR scope IN p..3 LOOP
        INSERT INTO totalwar_ranking_facts VALUES(u,e,scope,true,k,s,at_time,b,o,tie)
        ON CONFLICT(user_id,totalwar_id,phase,include_prior,commit_key) DO UPDATE SET score=EXCLUDED.score,
            completed_at=EXCLUDED.completed_at,battle_id=EXCLUDED.battle_id,operation_id=EXCLUDED.operation_id,tie_key=EXCLUDED.tie_key
        WHERE (EXCLUDED.completed_at,EXCLUDED.tie_key)<(totalwar_ranking_facts.completed_at,totalwar_ranking_facts.tie_key);
    END LOOP;
    INSERT INTO totalwar_ranking_facts VALUES(u,e,p,false,k,s,at_time,b,o,tie)
    ON CONFLICT(user_id,totalwar_id,phase,include_prior,commit_key) DO UPDATE SET score=EXCLUDED.score,
        completed_at=EXCLUDED.completed_at,battle_id=EXCLUDED.battle_id,operation_id=EXCLUDED.operation_id,tie_key=EXCLUDED.tie_key
    WHERE (EXCLUDED.completed_at,EXCLUDED.tie_key)<(totalwar_ranking_facts.completed_at,totalwar_ranking_facts.tie_key);
END $$;
CREATE FUNCTION project_totalwar_battle_candidate() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE s numeric;
BEGIN
    IF NEW.outcome='finished' AND NEW.completed_at IS NOT NULL AND NEW.result_json ? 'commit_snapshot' THEN
        SELECT SUM((r->'score'->>'chunk_36_25')::numeric*1000000000000000000000000::numeric+
            (r->'score'->>'chunk_24_13')::numeric*1000000000000::numeric+(r->'score'->>'chunk_12_1')::numeric)
        INTO s FROM jsonb_array_elements(NEW.result_json->'commit_snapshot') r;
        PERFORM save_totalwar_ranking_candidate(NEW.user_id,NEW.totalwar_id,NEW.event_phase,
            'battle:'||COALESCE(NEW.result_json->>'commit_id','<null>'),s,NEW.completed_at,NEW.battle_id,NULL,NEW.battle_id::text);
        PERFORM project_totalwar_score(NEW.user_id,'native:'||(NEW.result_json->>'commit_id'));
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER project_totalwar_battle_candidate AFTER INSERT OR UPDATE OF result_json,outcome,completed_at ON player_totalwar_battles
FOR EACH ROW EXECUTE FUNCTION project_totalwar_battle_candidate();

CREATE FUNCTION project_totalwar_score(u bigint,o text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE m player_totalwar_mission_commits; p integer; receipt player_operations; prior totalwar_ranking_score_facts;
BEGIN
    SELECT * INTO m FROM player_totalwar_mission_commits WHERE user_id=u AND operation_id=o;
    IF NOT FOUND THEN RETURN; END IF;
    p=m.event_phase;
    IF p IS NULL THEN
        SELECT (response_json::jsonb#>>'{updated_user_data,user_totalwar_status,checked_event_phase}')::int INTO p
        FROM player_operations WHERE user_id=u AND operation_id=o AND route IN('specialized/totalwar_commit_score','specialized/totalwar_commit_score_skip') LIMIT 1;
    END IF;
    IF p IS NULL THEN
        SELECT event_phase INTO p FROM player_totalwar_battles WHERE user_id=u AND totalwar_id=m.totalwar_id
            AND result_json ? 'commit_id' AND 'native:'||(result_json->>'commit_id')=o ORDER BY completed_at,battle_id LIMIT 1;
    END IF;
    SELECT * INTO prior FROM totalwar_ranking_score_facts WHERE user_id=u AND operation_id=o;
    IF FOUND AND (prior.totalwar_id,prior.phase,prior.score,prior.committed_at) IS NOT DISTINCT FROM
        (m.totalwar_id,p,m.single_score*m.commit_count,m.committed_at) THEN RETURN; END IF;
    IF prior.phase IS NOT NULL THEN
        UPDATE totalwar_ranking_totals SET score=score-prior.score WHERE user_id=u AND totalwar_id=prior.totalwar_id AND phase=prior.phase;
    END IF;
    INSERT INTO totalwar_ranking_score_facts VALUES(u,o,m.totalwar_id,p,m.single_score*m.commit_count,m.committed_at)
    ON CONFLICT(user_id,operation_id) DO UPDATE SET totalwar_id=EXCLUDED.totalwar_id,phase=EXCLUDED.phase,score=EXCLUDED.score,committed_at=EXCLUDED.committed_at;
    IF p IS NOT NULL THEN
        INSERT INTO totalwar_ranking_totals VALUES(u,m.totalwar_id,p,m.single_score*m.commit_count,m.committed_at)
        ON CONFLICT(totalwar_id,phase,user_id) DO UPDATE SET score=totalwar_ranking_totals.score+EXCLUDED.score,
            updated_at=GREATEST(totalwar_ranking_totals.updated_at,EXCLUDED.updated_at);
    END IF;
    SELECT * INTO receipt FROM player_operations WHERE user_id=u AND operation_id=o AND route='specialized/totalwar_retained_commit' AND state='completed';
    IF FOUND AND m.event_phase IS NOT NULL THEN
        PERFORM save_totalwar_ranking_candidate(u,m.totalwar_id,m.event_phase,'retained:'||o,m.single_score,receipt.completed_at,NULL,o,o);
    END IF;
END $$;
CREATE FUNCTION project_totalwar_mission_commit() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO totalwar_mission_hours VALUES(NEW.user_id,NEW.totalwar_id,date_bin('1 hour',NEW.committed_at,'2000-01-01Z'),NEW.commit_count,NEW.single_score)
    ON CONFLICT(user_id,totalwar_id,hour) DO UPDATE SET commit_count=totalwar_mission_hours.commit_count+EXCLUDED.commit_count,
        best_score=GREATEST(totalwar_mission_hours.best_score,EXCLUDED.best_score);
    PERFORM project_totalwar_score(NEW.user_id,NEW.operation_id);
    RETURN NULL;
END $$;
CREATE TRIGGER project_totalwar_mission_commit AFTER INSERT ON player_totalwar_mission_commits FOR EACH ROW EXECUTE FUNCTION project_totalwar_mission_commit();
CREATE FUNCTION project_gameplay_operation() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.route='specialized/totalwar_skip_participation' THEN
        DELETE FROM featured_victory_facts WHERE source_kind='skip' AND source_id=NEW.user_id||':'||NEW.operation_id;
        IF NEW.state='completed' THEN
            -- Unlike battle rosters, legacy skip receipts count duplicate entries.
            INSERT INTO featured_victory_facts
            SELECT 'skip',NEW.user_id||':'||NEW.operation_id,NEW.user_id,unit::int,NEW.completed_at,
                COUNT(*)*(NEW.response_json::jsonb->>'count')::bigint
            FROM jsonb_array_elements_text(NEW.response_json::jsonb->'units') unit GROUP BY unit;
        END IF;
    ELSIF NEW.state='completed' THEN
        PERFORM project_totalwar_score(NEW.user_id,NEW.operation_id);
    END IF;
    RETURN NULL;
END $$;
CREATE TRIGGER project_gameplay_operation AFTER INSERT OR UPDATE OF state,response_json,completed_at ON player_operations
FOR EACH ROW WHEN(NEW.route IN('specialized/totalwar_skip_participation','specialized/totalwar_commit_score','specialized/totalwar_commit_score_skip','specialized/totalwar_retained_commit'))
EXECUTE FUNCTION project_gameplay_operation();

INSERT INTO featured_victory_facts
SELECT 'skip',o.user_id||':'||o.operation_id,o.user_id,unit::int,o.completed_at,COUNT(*)*(o.response_json::jsonb->>'count')::bigint
FROM player_operations o CROSS JOIN LATERAL jsonb_array_elements_text(o.response_json::jsonb->'units') unit
WHERE o.route='specialized/totalwar_skip_participation' AND o.state='completed'
GROUP BY o.user_id,o.operation_id,unit,o.completed_at,o.response_json;

-- Seed unique commit pointers in a batch, with one indexed best lookup per player/phase.
ALTER TABLE totalwar_ranking_facts DISABLE TRIGGER project_totalwar_best;
WITH candidates AS (
    SELECT b.user_id,b.totalwar_id,b.event_phase,'battle:'||COALESCE(b.result_json->>'commit_id','<null>') k,
        (SELECT SUM((r->'score'->>'chunk_36_25')::numeric*1000000000000000000000000::numeric+
            (r->'score'->>'chunk_24_13')::numeric*1000000000000::numeric+(r->'score'->>'chunk_12_1')::numeric)
         FROM jsonb_array_elements(b.result_json->'commit_snapshot') r) score,
        b.completed_at,b.battle_id,NULL::text operation_id,b.battle_id::text tie_key
    FROM player_totalwar_battles b WHERE b.outcome='finished' AND b.result_json ? 'commit_snapshot'
    UNION ALL
    SELECT m.user_id,m.totalwar_id,m.event_phase,'retained:'||m.operation_id,m.single_score,o.completed_at,NULL,m.operation_id,m.operation_id
    FROM player_totalwar_mission_commits m JOIN player_operations o USING(user_id,operation_id)
    WHERE m.event_phase IS NOT NULL AND o.route='specialized/totalwar_retained_commit' AND o.state='completed'
), expanded AS (
    SELECT c.*,scope,prior FROM candidates c CROSS JOIN LATERAL (
        SELECT c.event_phase scope,false prior UNION ALL SELECT generate_series(c.event_phase,3),true
    ) x
)
INSERT INTO totalwar_ranking_facts
SELECT DISTINCT ON(user_id,totalwar_id,scope,prior,k) user_id,totalwar_id,scope,prior,k,score,completed_at,battle_id,operation_id,tie_key
FROM expanded ORDER BY user_id,totalwar_id,scope,prior,k,completed_at,tie_key;
INSERT INTO totalwar_ranking_best
SELECT DISTINCT ON(user_id,totalwar_id,phase,include_prior) user_id,totalwar_id,phase,include_prior,score,completed_at,battle_id,operation_id
FROM totalwar_ranking_facts ORDER BY user_id,totalwar_id,phase,include_prior,score DESC,completed_at,tie_key;
ALTER TABLE totalwar_ranking_facts ENABLE TRIGGER project_totalwar_best;
INSERT INTO totalwar_ranking_score_facts
SELECT m.user_id,m.operation_id,m.totalwar_id,COALESCE(m.event_phase,
    (o.response_json::jsonb#>>'{updated_user_data,user_totalwar_status,checked_event_phase}')::int,legacy.event_phase),
    m.single_score*m.commit_count,m.committed_at
FROM player_totalwar_mission_commits m
LEFT JOIN player_operations o ON m.event_phase IS NULL AND o.user_id=m.user_id AND o.operation_id=m.operation_id
    AND o.route IN('specialized/totalwar_commit_score','specialized/totalwar_commit_score_skip')
LEFT JOIN LATERAL (
    SELECT b.event_phase FROM player_totalwar_battles b WHERE m.event_phase IS NULL
        AND (o.response_json::jsonb#>>'{updated_user_data,user_totalwar_status,checked_event_phase}') IS NULL
        AND b.user_id=m.user_id AND b.totalwar_id=m.totalwar_id AND b.result_json ? 'commit_id'
        AND 'native:'||(b.result_json->>'commit_id')=m.operation_id ORDER BY b.completed_at,b.battle_id LIMIT 1
) legacy ON true;
INSERT INTO totalwar_ranking_totals
SELECT user_id,totalwar_id,phase,SUM(score),MAX(committed_at) FROM totalwar_ranking_score_facts
WHERE phase IS NOT NULL GROUP BY user_id,totalwar_id,phase;
