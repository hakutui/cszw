-- Read compact, durable claims instead of detoasting every historical battle
-- once per skip. Retain the exact old paid-level set, including legacy gaps.
CREATE TABLE player_raid_level_clear_claims (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    raid_id INTEGER NOT NULL CHECK (raid_id > 0),
    raid_level INTEGER NOT NULL CHECK (raid_level BETWEEN 1 AND 1000),
    PRIMARY KEY (user_id, raid_id, raid_level)
);

INSERT INTO player_raid_level_clear_claims(user_id, raid_id, raid_level)
SELECT DISTINCT b.user_id, b.raid_id, paid.level::integer
FROM player_raid_boss_battles b
CROSS JOIN LATERAL jsonb_array_elements_text(
    COALESCE(b.result_json->'claimed_level_clear_levels', jsonb_build_array(b.raid_level))
) AS paid(level)
WHERE b.outcome='finished' AND b.status=30
    AND b.remaining_boss_hp=0 AND b.completed_at IS NOT NULL;

CREATE INDEX player_raid_boss_battles_cleared_level
    ON player_raid_boss_battles(user_id, raid_id, raid_level DESC)
    WHERE outcome='finished' AND status=30
        AND remaining_boss_hp=0 AND completed_at IS NOT NULL;

-- Keep the derived claims atomic with the authoritative battle receipt. This
-- also supports the schema-compatible recovery server's original settlement.
CREATE FUNCTION record_raid_level_clear_claims() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO player_raid_level_clear_claims(user_id, raid_id, raid_level)
    SELECT NEW.user_id, NEW.raid_id, paid.level::integer
    FROM jsonb_array_elements_text(COALESCE(
        NEW.result_json->'claimed_level_clear_levels', jsonb_build_array(NEW.raid_level)
    )) AS paid(level)
    ON CONFLICT DO NOTHING;
    RETURN NEW;
END;
$$;

CREATE TRIGGER record_raid_level_clear_claims
AFTER INSERT OR UPDATE OF result_json, outcome, status, remaining_boss_hp, completed_at
ON player_raid_boss_battles
FOR EACH ROW
WHEN (NEW.outcome='finished' AND NEW.status=30
    AND NEW.remaining_boss_hp=0 AND NEW.completed_at IS NOT NULL)
EXECUTE FUNCTION record_raid_level_clear_claims();
