-- Keep phase selection beside the score. Parsing thousands of large reward
-- receipts on every ranking request exceeds the native transport timeout.
ALTER TABLE player_totalwar_mission_commits
    ADD COLUMN event_phase INTEGER CHECK (event_phase > 0);

WITH receipt_phases AS MATERIALIZED (
    SELECT m.user_id,m.operation_id,
        json_extract_path_text(o.response_json::json,
            'updated_user_data','user_totalwar_status','checked_event_phase')::int event_phase
    FROM player_totalwar_mission_commits m
    JOIN player_operations o ON o.user_id=m.user_id AND o.operation_id=m.operation_id
        AND o.route IN ('specialized/totalwar_commit_score','specialized/totalwar_commit_score_skip')
    WHERE o.state='completed'
)
UPDATE player_totalwar_mission_commits m SET event_phase=r.event_phase
FROM receipt_phases r WHERE r.user_id=m.user_id AND r.operation_id=m.operation_id
    AND r.event_phase > 0;

-- Migration 0149 imported native commits without a player_operations receipt.
WITH legacy_phases AS (
    SELECT DISTINCT ON(user_id,totalwar_id,result_json->>'commit_id')
        user_id,totalwar_id,'native:' || (result_json->>'commit_id') operation_id,event_phase
    FROM player_totalwar_battles WHERE result_json ? 'commit_id'
    ORDER BY user_id,totalwar_id,result_json->>'commit_id',completed_at,battle_id
)
UPDATE player_totalwar_mission_commits m SET event_phase=b.event_phase
FROM legacy_phases b WHERE m.event_phase IS NULL AND b.user_id=m.user_id
    AND b.totalwar_id=m.totalwar_id AND b.operation_id=m.operation_id;

CREATE INDEX totalwar_mission_commits_by_phase
    ON player_totalwar_mission_commits(totalwar_id,event_phase,user_id)
    INCLUDE(single_score,commit_count,committed_at);
