CREATE TABLE IF NOT EXISTS catalog_rank_passives (
    unit_id INTEGER PRIMARY KEY CHECK (unit_id > 0),
    skill_id INTEGER NOT NULL CHECK (skill_id > 0)
);
DO $rank_passive$
DECLARE
    rank_mapping RECORD;
BEGIN
    IF EXISTS (
        SELECT 1 FROM player_units u LEFT JOIN catalog_rank_passives r USING (unit_id)
        WHERE u.unit_rank BETWEEN 3 AND 5 AND r.unit_id IS NULL
    ) THEN
        RAISE EXCEPTION 'Populate catalog_rank_passives before migrating existing players';
    END IF;
    FOR rank_mapping IN SELECT unit_id, skill_id FROM catalog_rank_passives
    LOOP
        IF EXISTS (
            SELECT 1 FROM player_units u
            JOIN player_unit_skills s ON s.user_id=u.user_id AND s.unit_id=u.unit_id
            WHERE u.unit_id=rank_mapping.unit_id AND u.unit_rank BETWEEN 3 AND 5
              AND s.learning_type=0
              AND ((s.skill_slot=3 AND s.skill_id<>rank_mapping.skill_id)
                   OR (s.skill_id=rank_mapping.skill_id AND s.skill_slot<>3))
        ) THEN
            RAISE EXCEPTION 'Rank passive migration conflicts for unit %', rank_mapping.unit_id;
        END IF;
        INSERT INTO player_unit_skills
            (user_id,unit_id,learning_type,skill_slot,skill_id,skill_level,updated_at)
        SELECT u.user_id,u.unit_id,0,3,rank_mapping.skill_id,1,NOW()
        FROM player_units u
        WHERE u.unit_id=rank_mapping.unit_id AND u.unit_rank BETWEEN 3 AND 5
        ON CONFLICT (user_id,unit_id,learning_type,skill_slot) DO NOTHING;
    END LOOP;
END;
$rank_passive$;
