ALTER TABLE player_unit_skill_level_up_operations
    ADD COLUMN entry_count INTEGER NOT NULL DEFAULT 1
        CHECK (entry_count BETWEEN 1 AND 3);

ALTER TABLE player_unit_skill_level_up_operations
    ALTER COLUMN learning_type DROP NOT NULL,
    ALTER COLUMN skill_slot DROP NOT NULL,
    ALTER COLUMN skill_id DROP NOT NULL,
    ALTER COLUMN before_level DROP NOT NULL,
    ALTER COLUMN after_level DROP NOT NULL;

-- PostgreSQL also assigns table-level names to cross-column level checks.
-- Select only the old snapshot check; do not guess its generated suffix.
DO $$
DECLARE
    snapshot_constraint TEXT;
BEGIN
    SELECT conname INTO STRICT snapshot_constraint
    FROM pg_constraint
    WHERE conrelid = 'player_unit_skill_level_up_operations'::regclass
      AND contype = 'c'
      AND pg_get_constraintdef(oid) LIKE '%rule_snapshot_json @>%';
    EXECUTE format('ALTER TABLE player_unit_skill_level_up_operations DROP CONSTRAINT %I',
        snapshot_constraint);
END;
$$;

CREATE FUNCTION player_unit_skill_level_up_batch_snapshot_is_valid(
    snapshot JSONB,
    expected_entry_count INTEGER,
    expected_revision TEXT,
    expected_unit_id INTEGER,
    expected_total_cost INTEGER)
RETURNS BOOLEAN
LANGUAGE plpgsql
IMMUTABLE
STRICT
AS $$
DECLARE
    skill JSONB;
    skill_cost NUMERIC;
    total_cost NUMERIC := 0;
    slot_keys TEXT[] := ARRAY[]::TEXT[];
    skill_ids TEXT[] := ARRAY[]::TEXT[];
    slot_key TEXT;
    skill_id TEXT;
BEGIN
    IF expected_entry_count NOT BETWEEN 2 AND 3
        OR expected_unit_id <= 0
        OR expected_total_cost <= 0
        OR jsonb_typeof(snapshot) IS DISTINCT FROM 'object'
        OR jsonb_typeof(snapshot -> 'revision') IS DISTINCT FROM 'string'
        OR snapshot ->> 'revision' <> expected_revision
        OR jsonb_typeof(snapshot -> 'unit_id') IS DISTINCT FROM 'number'
        OR snapshot ->> 'unit_id' <> expected_unit_id::TEXT
        OR jsonb_typeof(snapshot -> 'skill_point_cost') IS DISTINCT FROM 'number'
        OR snapshot ->> 'skill_point_cost' !~ '^[1-9][0-9]*$'
        OR (snapshot ->> 'skill_point_cost')::NUMERIC <> expected_total_cost
        OR jsonb_typeof(snapshot -> 'skills') IS DISTINCT FROM 'array'
        OR jsonb_array_length(snapshot -> 'skills') <> expected_entry_count THEN
        RETURN FALSE;
    END IF;

    FOR skill IN SELECT value FROM jsonb_array_elements(snapshot -> 'skills') LOOP
        IF jsonb_typeof(skill) IS DISTINCT FROM 'object'
            OR jsonb_typeof(skill -> 'revision') IS DISTINCT FROM 'string'
            OR skill ->> 'revision' <> expected_revision
            OR jsonb_typeof(skill -> 'unit_id') IS DISTINCT FROM 'number'
            OR skill ->> 'unit_id' <> expected_unit_id::TEXT
            OR jsonb_typeof(skill -> 'learning_type') IS DISTINCT FROM 'number'
            OR skill ->> 'learning_type' !~ '^(0|[1-9][0-9]*)$'
            OR jsonb_typeof(skill -> 'skill_slot') IS DISTINCT FROM 'number'
            OR skill ->> 'skill_slot' !~ '^[1-9][0-9]*$'
            OR jsonb_typeof(skill -> 'skill_id') IS DISTINCT FROM 'number'
            OR skill ->> 'skill_id' !~ '^[1-9][0-9]*$'
            OR jsonb_typeof(skill -> 'before_level') IS DISTINCT FROM 'number'
            OR skill ->> 'before_level' !~ '^[1-9][0-9]*$'
            OR jsonb_typeof(skill -> 'after_level') IS DISTINCT FROM 'number'
            OR skill ->> 'after_level' !~ '^[1-9][0-9]*$'
            OR jsonb_typeof(skill -> 'skill_point_cost') IS DISTINCT FROM 'number'
            OR skill ->> 'skill_point_cost' !~ '^[1-9][0-9]*$'
            OR jsonb_typeof(skill -> 'unit_rank') IS DISTINCT FROM 'number'
            OR skill ->> 'unit_rank' !~ '^[1-9][0-9]*$'
            OR jsonb_typeof(skill -> 'promotion_level') IS DISTINCT FROM 'number'
            OR skill ->> 'promotion_level' !~ '^(0|[1-9][0-9]*)$'
            OR jsonb_typeof(skill -> 'maximum_level') IS DISTINCT FROM 'number'
            OR skill ->> 'maximum_level' !~ '^[1-9][0-9]*$'
            OR jsonb_typeof(skill -> 'requires_existing_skill') IS DISTINCT FROM 'boolean'
            OR (
                jsonb_typeof(skill -> 'role') IS DISTINCT FROM 'number'
                AND jsonb_typeof(skill -> 'role') IS DISTINCT FROM 'string'
            ) THEN
            RETURN FALSE;
        END IF;

        IF (skill ->> 'before_level')::NUMERIC NOT BETWEEN 1 AND 14
            OR (skill ->> 'after_level')::NUMERIC NOT BETWEEN 2 AND 15
            OR (skill ->> 'after_level')::NUMERIC <= (skill ->> 'before_level')::NUMERIC
            OR (skill ->> 'maximum_level')::NUMERIC < (skill ->> 'after_level')::NUMERIC THEN
            RETURN FALSE;
        END IF;

        slot_key := (skill ->> 'learning_type') || ':' || (skill ->> 'skill_slot');
        skill_id := skill ->> 'skill_id';
        IF slot_key = ANY(slot_keys) OR skill_id = ANY(skill_ids) THEN
            RETURN FALSE;
        END IF;
        slot_keys := array_append(slot_keys, slot_key);
        skill_ids := array_append(skill_ids, skill_id);

        skill_cost := (skill ->> 'skill_point_cost')::NUMERIC;
        total_cost := total_cost + skill_cost;
    END LOOP;

    RETURN total_cost = expected_total_cost;
END;
$$;

ALTER TABLE player_unit_skill_level_up_operations
    ADD CONSTRAINT ck_player_unit_skill_level_up_operations_batch_snapshot
    CHECK (
        (
            entry_count = 1
            AND learning_type IS NOT NULL
            AND skill_slot IS NOT NULL
            AND skill_id IS NOT NULL
            AND before_level IS NOT NULL
            AND after_level IS NOT NULL
            AND rule_snapshot_json @> jsonb_build_object(
                'revision', rule_revision,
                'unit_id', unit_id,
                'learning_type', learning_type,
                'skill_slot', skill_slot,
                'skill_id', skill_id,
                'before_level', before_level,
                'after_level', after_level,
                'skill_point_cost', use_skill_pt
            )
        )
        OR
        (
            entry_count BETWEEN 2 AND 3
            AND learning_type IS NULL
            AND skill_slot IS NULL
            AND skill_id IS NULL
            AND before_level IS NULL
            AND after_level IS NULL
            AND player_unit_skill_level_up_batch_snapshot_is_valid(
                rule_snapshot_json,
                entry_count,
                rule_revision,
                unit_id,
                use_skill_pt
            )
        )
    );
