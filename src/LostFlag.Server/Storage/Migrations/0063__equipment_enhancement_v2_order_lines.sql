SET LOCAL lock_timeout = '5s';

CREATE TABLE equipment_enhancement_v2_orders (
    enhancement_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NULL CHECK (
        operation_id IS NULL OR
        (char_length(operation_id) BETWEEN 1 AND 128 AND
         operation_id ~ '^[A-Za-z0-9._:-]+$')),
    request_fingerprint TEXT NOT NULL
        CHECK (char_length(request_fingerprint) BETWEEN 1 AND 128),
    rule_revision TEXT NOT NULL CHECK (
        rule_revision = 'lostflag-equipment-enhance-master-57701-levels/v2'),
    catalog_revision TEXT NOT NULL CHECK (
        catalog_revision = 'equipment-progression-57701/v1'),
    base_auth_id INTEGER NOT NULL CHECK (base_auth_id > 0),
    target_equipment_id INTEGER NOT NULL CHECK (target_equipment_id > 0),
    material_auth_ids_json JSONB NOT NULL CHECK (
        jsonb_typeof(material_auth_ids_json) = 'array' AND
        jsonb_array_length(material_auth_ids_json) BETWEEN 1 AND 100),
    material_count INTEGER NOT NULL CHECK (material_count BETWEEN 1 AND 100),
    before_level INTEGER NOT NULL CHECK (before_level > 0),
    before_exp INTEGER NOT NULL CHECK (before_exp >= 0),
    before_extended_count INTEGER NOT NULL CHECK (before_extended_count >= 0),
    after_level INTEGER NOT NULL CHECK (after_level >= before_level),
    after_exp INTEGER NOT NULL CHECK (after_exp > before_exp),
    after_extended_count INTEGER NOT NULL CHECK (
        after_extended_count = before_extended_count),
    level_cap INTEGER NOT NULL CHECK (level_cap >= after_level),
    cap_exp INTEGER NOT NULL CHECK (cap_exp >= after_exp),
    offered_exp INTEGER NOT NULL CHECK (offered_exp > 0),
    applied_exp INTEGER NOT NULL CHECK (
        applied_exp > 0 AND applied_exp = after_exp - before_exp),
    overflow_exp INTEGER NOT NULL CHECK (
        overflow_exp >= 0 AND offered_exp = applied_exp + overflow_exp),
    response_json TEXT NOT NULL
        CHECK (char_length(response_json) BETWEEN 1 AND 262144),
    requested_at TIMESTAMPTZ NOT NULL,
    replay_until TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ NOT NULL,
    UNIQUE (enhancement_id, user_id),
    CONSTRAINT fk_equipment_enhancement_v2_target
        FOREIGN KEY (user_id, base_auth_id)
        REFERENCES player_equipments(user_id, auth_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED,
    CHECK (completed_at >= requested_at),
    CHECK (replay_until = completed_at + INTERVAL '15 seconds')
);

CREATE UNIQUE INDEX ux_equipment_enhancement_v2_orders_user_operation
    ON equipment_enhancement_v2_orders (user_id, operation_id)
    WHERE operation_id IS NOT NULL;

CREATE INDEX ix_equipment_enhancement_v2_orders_transport_replay
    ON equipment_enhancement_v2_orders
        (user_id, request_fingerprint, replay_until DESC)
    WHERE operation_id IS NULL;

CREATE TABLE equipment_enhancement_v2_order_materials (
    enhancement_id UUID NOT NULL,
    user_id BIGINT NOT NULL,
    material_index INTEGER NOT NULL CHECK (material_index BETWEEN 1 AND 100),
    material_auth_id INTEGER NOT NULL CHECK (material_auth_id > 0),
    material_equipment_id INTEGER NOT NULL CHECK (material_equipment_id > 0),
    material_exp INTEGER NOT NULL CHECK (material_exp > 0),
    before_level INTEGER NOT NULL CHECK (before_level = 1),
    before_exp INTEGER NOT NULL CHECK (before_exp = 0),
    before_extended_count INTEGER NOT NULL CHECK (before_extended_count = 0),
    PRIMARY KEY (enhancement_id, user_id, material_index),
    UNIQUE (enhancement_id, user_id, material_auth_id),
    UNIQUE (enhancement_id, user_id, material_index, material_auth_id),
    CONSTRAINT fk_equipment_enhancement_v2_material_order
        FOREIGN KEY (enhancement_id, user_id)
        REFERENCES equipment_enhancement_v2_orders(enhancement_id, user_id)
        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT fk_equipment_enhancement_v2_material_equipment
        FOREIGN KEY (user_id, material_auth_id)
        REFERENCES player_equipments(user_id, auth_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED
);

ALTER TABLE player_equipments
    ADD COLUMN consumed_by_enhancement_v2_id UUID NULL,
    ADD COLUMN consumed_by_enhancement_v2_material_index INTEGER NULL;

ALTER TABLE player_equipments
    DROP CONSTRAINT ck_player_equipments_consumption_pair,
    ADD CONSTRAINT ck_player_equipments_consumption_pair CHECK (
        (consumed_at IS NULL AND
         consumed_by_enhancement_id IS NULL AND
         consumed_by_enhancement_v2_id IS NULL AND
         consumed_by_enhancement_v2_material_index IS NULL) OR
        (consumed_at IS NOT NULL AND
         consumed_by_enhancement_id IS NOT NULL AND
         consumed_by_enhancement_v2_id IS NULL AND
         consumed_by_enhancement_v2_material_index IS NULL) OR
        (consumed_at IS NOT NULL AND
         consumed_by_enhancement_id IS NULL AND
         consumed_by_enhancement_v2_id IS NOT NULL AND
         consumed_by_enhancement_v2_material_index IS NOT NULL)),
    ADD CONSTRAINT fk_player_equipments_enhancement_v2_consumption
        FOREIGN KEY (
            consumed_by_enhancement_v2_id,
            user_id,
            consumed_by_enhancement_v2_material_index,
            auth_id)
        REFERENCES equipment_enhancement_v2_order_materials(
            enhancement_id,
            user_id,
            material_index,
            material_auth_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED;

CREATE FUNCTION validate_equipment_enhancement_v2_order(
    checked_enhancement_id UUID,
    checked_user_id BIGINT)
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
    expected equipment_enhancement_v2_orders%ROWTYPE;
    actual_count INTEGER;
    actual_auth_ids JSONB;
    actual_exp INTEGER;
    actual_consumed INTEGER;
    minimum_index INTEGER;
    maximum_index INTEGER;
BEGIN
    SELECT *
    INTO expected
    FROM equipment_enhancement_v2_orders
    WHERE enhancement_id = checked_enhancement_id
      AND user_id = checked_user_id;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    SELECT COUNT(*)::INTEGER,
           COALESCE(jsonb_agg(
               material.material_auth_id ORDER BY material.material_index), '[]'::JSONB),
           COALESCE(SUM(material.material_exp), 0)::INTEGER,
           COUNT(equipment.auth_id)::INTEGER,
           MIN(material.material_index),
           MAX(material.material_index)
    INTO actual_count,
         actual_auth_ids,
         actual_exp,
         actual_consumed,
         minimum_index,
         maximum_index
    FROM equipment_enhancement_v2_order_materials AS material
    LEFT JOIN player_equipments AS equipment
      ON equipment.user_id = material.user_id
     AND equipment.auth_id = material.material_auth_id
     AND equipment.equipment_id = material.material_equipment_id
     AND equipment.status = 0
     AND equipment.level = material.before_level
     AND equipment.exp = material.before_exp
     AND equipment.extended_count = material.before_extended_count
     AND equipment.consumed_at IS NOT NULL
     AND equipment.consumed_by_enhancement_id IS NULL
     AND equipment.consumed_by_enhancement_v2_id = material.enhancement_id
     AND equipment.consumed_by_enhancement_v2_material_index =
         material.material_index
    WHERE material.enhancement_id = checked_enhancement_id
      AND material.user_id = checked_user_id;

    IF actual_count <> expected.material_count OR
       actual_auth_ids <> expected.material_auth_ids_json OR
       actual_exp <> expected.offered_exp OR
       actual_consumed <> expected.material_count OR
       minimum_index <> 1 OR
       maximum_index <> expected.material_count OR
       NOT EXISTS (
           SELECT 1
           FROM player_equipments AS target
           WHERE target.user_id = expected.user_id
             AND target.auth_id = expected.base_auth_id
             AND target.equipment_id = expected.target_equipment_id
             AND target.level = expected.after_level
             AND target.exp = expected.after_exp
             AND target.extended_count = expected.after_extended_count
             AND target.sold_at IS NULL
             AND target.consumed_at IS NULL
             AND target.warehouse_id IS NULL) OR
       EXISTS (
           SELECT 1
           FROM equipment_enhancement_v2_order_materials AS material
           WHERE material.enhancement_id = checked_enhancement_id
             AND material.user_id = checked_user_id
             AND material.material_auth_id = expected.base_auth_id) THEN
        RAISE EXCEPTION
            'equipment enhancement v2 order % has inconsistent material lines',
            checked_enhancement_id
            USING ERRCODE = '23514';
    END IF;
END;
$$;

CREATE FUNCTION validate_equipment_enhancement_v2_order_trigger()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF TG_OP <> 'DELETE' THEN
        PERFORM validate_equipment_enhancement_v2_order(
            NEW.enhancement_id,
            NEW.user_id);
    END IF;
    IF TG_OP = 'DELETE' THEN
        PERFORM validate_equipment_enhancement_v2_order(
            OLD.enhancement_id,
            OLD.user_id);
    ELSIF TG_OP = 'UPDATE' AND
          (NEW.enhancement_id IS DISTINCT FROM OLD.enhancement_id OR
           NEW.user_id IS DISTINCT FROM OLD.user_id) THEN
        PERFORM validate_equipment_enhancement_v2_order(
            OLD.enhancement_id,
            OLD.user_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE CONSTRAINT TRIGGER ck_equipment_enhancement_v2_order_lines
AFTER INSERT OR UPDATE OR DELETE ON equipment_enhancement_v2_orders
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_enhancement_v2_order_trigger();

CREATE CONSTRAINT TRIGGER ck_equipment_enhancement_v2_material_lines
AFTER INSERT OR UPDATE OR DELETE ON equipment_enhancement_v2_order_materials
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_enhancement_v2_order_trigger();

CREATE FUNCTION validate_equipment_enhancement_v2_consumption_trigger()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF TG_OP IN ('INSERT', 'UPDATE') AND
       NEW.consumed_by_enhancement_v2_id IS NOT NULL THEN
        PERFORM validate_equipment_enhancement_v2_order(
            NEW.consumed_by_enhancement_v2_id,
            NEW.user_id);
    END IF;
    IF TG_OP = 'DELETE' AND OLD.consumed_by_enhancement_v2_id IS NOT NULL THEN
        PERFORM validate_equipment_enhancement_v2_order(
            OLD.consumed_by_enhancement_v2_id,
            OLD.user_id);
    ELSIF TG_OP = 'UPDATE' AND
          OLD.consumed_by_enhancement_v2_id IS NOT NULL AND
          (NEW.consumed_by_enhancement_v2_id IS DISTINCT FROM
               OLD.consumed_by_enhancement_v2_id OR
           NEW.consumed_by_enhancement_v2_material_index IS DISTINCT FROM
               OLD.consumed_by_enhancement_v2_material_index) THEN
        PERFORM validate_equipment_enhancement_v2_order(
            OLD.consumed_by_enhancement_v2_id,
            OLD.user_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE CONSTRAINT TRIGGER ck_player_equipment_enhancement_v2_consumption
AFTER INSERT OR UPDATE OR DELETE ON player_equipments
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_enhancement_v2_consumption_trigger();
