SET LOCAL lock_timeout = '5s';

CREATE TABLE specialized_gameplay_mission_claims (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mission_id INTEGER NOT NULL,
    scope_key TEXT NOT NULL,
    claim_date DATE NOT NULL,
    progress NUMERIC(36,0) NOT NULL CHECK (progress > 0),
    rewards_json JSONB NOT NULL,
    claimed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(user_id,mission_id,scope_key,claim_date)
);

CREATE TABLE player_ruin_reward_cycle_history (
    cycle_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    ruin_id INTEGER NOT NULL,
    run_id UUID NOT NULL,
    cycles BIGINT NOT NULL CHECK (cycles > 0),
    claimed_at TIMESTAMPTZ,
    UNIQUE(user_id,run_id,cycle_id)
);
CREATE INDEX ruin_reward_cycles_by_user ON player_ruin_reward_cycle_history(user_id,ruin_id,claimed_at);
-- Historical runs retain a lifetime count, but their claim dates cannot be recovered.
INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at)
SELECT run_id,user_id,ruin_id,run_id,claimed_cycles,NULL FROM player_ruin_explorations WHERE claimed_cycles > 0;

CREATE TABLE player_totalwar_mission_commits (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NOT NULL,
    totalwar_id INTEGER NOT NULL,
    commit_count INTEGER NOT NULL CHECK (commit_count > 0),
    single_score NUMERIC(36,0) NOT NULL CHECK (single_score >= 0),
    committed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(user_id,operation_id)
);
CREATE INDEX totalwar_mission_commits_by_user ON player_totalwar_mission_commits(user_id,totalwar_id,committed_at);
-- One native commit can own several stage rows. Preserve each commit once.
INSERT INTO player_totalwar_mission_commits(user_id,operation_id,totalwar_id,commit_count,single_score,committed_at)
SELECT user_id,'native:' || commit_id,totalwar_id,1,
    (SELECT COALESCE(SUM((item->'score'->>'chunk_36_25')::numeric * 1000000000000000000000000 +
        (item->'score'->>'chunk_24_13')::numeric * 1000000000000 + (item->'score'->>'chunk_12_1')::numeric),0)
     FROM jsonb_array_elements(commit_snapshot) item),committed_at
FROM (SELECT DISTINCT ON(user_id,result_json->>'commit_id') user_id,totalwar_id,
        result_json->>'commit_id' commit_id,result_json->'commit_snapshot' commit_snapshot,
        updated_at committed_at FROM player_totalwar_battles
      WHERE result_json ? 'commit_id' AND jsonb_typeof(result_json->'commit_snapshot')='array'
      ORDER BY user_id,result_json->>'commit_id',updated_at DESC) commits;
