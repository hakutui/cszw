SET LOCAL lock_timeout = '5s';

-- Compute scores when the history index is written, rather than decoding every
-- historical snapshot for each sweep. Numeric preserves all three native chunks.
CREATE FUNCTION totalwar_commit_snapshot_score(snapshot jsonb)
RETURNS numeric LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT COALESCE(SUM((r->'score'->>'chunk_36_25')::numeric*1000000000000000000000000::numeric+
        (r->'score'->>'chunk_24_13')::numeric*1000000000000::numeric+
        (r->'score'->>'chunk_12_1')::numeric),0)
    FROM jsonb_array_elements(snapshot) r WHERE jsonb_typeof(r)='object';
$$;

CREATE INDEX totalwar_skip_best_snapshot ON player_totalwar_battles
    (user_id,totalwar_id,event_phase,totalwar_commit_snapshot_score(result_json->'commit_snapshot') DESC,
        (result_json->>'commit_id') ASC NULLS LAST,started_at DESC)
    WHERE outcome='finished' AND result_json ? 'commit_snapshot';
CREATE INDEX totalwar_skip_commit_latest ON player_totalwar_battles
    (user_id,totalwar_id,(COALESCE(result_json->>'commit_id','')),started_at DESC)
    WHERE outcome='finished' AND result_json ? 'commit_snapshot';
CREATE INDEX totalwar_skip_last_snapshot ON player_totalwar_battles
    (user_id,totalwar_id,event_phase,completed_at DESC,started_at DESC,(battle_id::text) DESC)
    WHERE outcome='finished' AND result_json ? 'commit_snapshot';
CREATE INDEX totalwar_retained_best_snapshot ON player_operations
    (user_id,((response_json::jsonb->>'totalwar_id')::integer),
        ((response_json::jsonb->>'event_phase')::integer),
        totalwar_commit_snapshot_score(response_json::jsonb->'snapshot') DESC,operation_id)
    WHERE route='specialized/totalwar_retained_commit' AND state='completed';
CREATE INDEX totalwar_retained_last_snapshot ON player_operations
    (user_id,((response_json::jsonb->>'totalwar_id')::integer),
        ((response_json::jsonb->>'event_phase')::integer),completed_at DESC,created_at DESC,operation_id DESC)
    WHERE route='specialized/totalwar_retained_commit' AND state='completed';

-- Legacy retained decks can omit auth IDs. Keep the exact JSON equality check
-- after this index condition, so a hash collision never weakens sale protection.
CREATE INDEX totalwar_retained_equipment_history ON player_totalwar_battles
    (user_id,totalwar_id,(md5(COALESCE(result_json->'stage_deck',result_json->'ranking_deck')::text)),event_phase)
    WHERE outcome='finished' AND completed_at IS NOT NULL;
