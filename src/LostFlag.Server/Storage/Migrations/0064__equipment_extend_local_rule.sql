SET LOCAL lock_timeout = '5s';

ALTER TABLE player_asset_balances
    ADD CONSTRAINT ck_player_asset_balances_growth_equipment CHECK (
        assortment_type <> 2501 OR
        (asset_id IN (12001, 22001, 32001, 13001, 23001, 33001) AND
         amount <= 2147483647));

ALTER TABLE player_present_inbox
    DROP CONSTRAINT player_present_inbox_check2,
    ADD CONSTRAINT ck_player_present_inbox_supported_asset CHECK (
        (assortment_type IN (1002, 1101, 3201) AND asset_id = 0) OR
        (assortment_type = 2201 AND asset_id > 0) OR
        (assortment_type = 2501 AND
         asset_id IN (12001, 22001, 32001, 13001, 23001, 33001)));

CREATE TABLE equipment_extension_orders (
    extension_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NULL CHECK (
        operation_id IS NULL OR
        (char_length(operation_id) BETWEEN 1 AND 128 AND
         operation_id ~ '^[A-Za-z0-9._:-]+$')),
    growth_asset_operation_key TEXT NULL CHECK (
        growth_asset_operation_key IS NULL OR
        char_length(growth_asset_operation_key) BETWEEN 1 AND 128),
    request_fingerprint TEXT NOT NULL
        CHECK (char_length(request_fingerprint) BETWEEN 1 AND 128),
    rule_revision TEXT NOT NULL CHECK (
        rule_revision = 'lostflag-equipment-extend-local/v1'),
    catalog_revision TEXT NOT NULL CHECK (
        catalog_revision = 'equipment-progression-57701/v1'),
    base_auth_id INTEGER NOT NULL CHECK (base_auth_id > 0),
    target_equipment_id INTEGER NOT NULL CHECK (target_equipment_id > 0),
    step_requirements_json JSONB NOT NULL CHECK (
        jsonb_typeof(step_requirements_json) = 'array' AND
        jsonb_array_length(step_requirements_json) BETWEEN 1 AND 100),
    required_material_count INTEGER NOT NULL CHECK (
        required_material_count BETWEEN 1 AND 100),
    required_growth_material_count INTEGER NOT NULL CHECK (
        required_growth_material_count BETWEEN 0 AND 100),
    normal_material_count INTEGER NOT NULL CHECK (
        normal_material_count BETWEEN 0 AND 100),
    growth_material_count INTEGER NOT NULL CHECK (
        growth_material_count BETWEEN 0 AND 100),
    gold_cost BIGINT NOT NULL CHECK (gold_cost = 0),
    before_level INTEGER NOT NULL CHECK (before_level > 0),
    before_exp INTEGER NOT NULL CHECK (before_exp >= 0),
    before_extended_count INTEGER NOT NULL CHECK (before_extended_count >= 0),
    before_level_cap INTEGER NOT NULL CHECK (before_level_cap >= before_level),
    after_level INTEGER NOT NULL CHECK (after_level = before_level),
    after_exp INTEGER NOT NULL CHECK (after_exp = before_exp),
    after_extended_count INTEGER NOT NULL CHECK (
        after_extended_count > before_extended_count),
    after_level_cap INTEGER NOT NULL CHECK (
        after_level_cap >= after_level AND after_level_cap > before_level_cap),
    response_json TEXT NOT NULL
        CHECK (char_length(response_json) BETWEEN 1 AND 262144),
    requested_at TIMESTAMPTZ NOT NULL,
    replay_until TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ NOT NULL,
    UNIQUE (extension_id, user_id),
    CONSTRAINT uq_equipment_extension_growth_asset_transaction
        UNIQUE (user_id, growth_asset_operation_key),
    CONSTRAINT fk_equipment_extension_target
        FOREIGN KEY (user_id, base_auth_id)
        REFERENCES player_equipments(user_id, auth_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT fk_equipment_extension_growth_asset_transaction
        FOREIGN KEY (user_id, growth_asset_operation_key)
        REFERENCES player_asset_transactions(user_id, operation_key)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED,
    CHECK (required_growth_material_count <= required_material_count),
    CHECK (normal_material_count + growth_material_count = required_material_count),
    CHECK (growth_material_count >= required_growth_material_count),
    CHECK (
        (growth_material_count = 0 AND growth_asset_operation_key IS NULL) OR
        (growth_material_count > 0 AND growth_asset_operation_key IS NOT NULL)),
    CHECK (completed_at >= requested_at),
    CHECK (replay_until = completed_at + INTERVAL '15 seconds')
);

CREATE UNIQUE INDEX ux_equipment_extension_orders_user_operation
    ON equipment_extension_orders (user_id, operation_id)
    WHERE operation_id IS NOT NULL;

CREATE INDEX ix_equipment_extension_orders_transport_replay
    ON equipment_extension_orders
        (user_id, request_fingerprint, replay_until DESC)
    WHERE operation_id IS NULL;

CREATE TABLE equipment_extension_order_materials (
    extension_id UUID NOT NULL,
    user_id BIGINT NOT NULL,
    material_index INTEGER NOT NULL CHECK (material_index BETWEEN 1 AND 100),
    material_auth_id INTEGER NOT NULL CHECK (material_auth_id > 0),
    material_equipment_id INTEGER NOT NULL CHECK (material_equipment_id > 0),
    before_level INTEGER NOT NULL CHECK (before_level = 1),
    before_exp INTEGER NOT NULL CHECK (before_exp = 0),
    before_extended_count INTEGER NOT NULL CHECK (before_extended_count = 0),
    PRIMARY KEY (extension_id, user_id, material_index),
    UNIQUE (extension_id, user_id, material_auth_id),
    UNIQUE (extension_id, user_id, material_index, material_auth_id),
    CONSTRAINT fk_equipment_extension_material_order
        FOREIGN KEY (extension_id, user_id)
        REFERENCES equipment_extension_orders(extension_id, user_id)
        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT fk_equipment_extension_material_equipment
        FOREIGN KEY (user_id, material_auth_id)
        REFERENCES player_equipments(user_id, auth_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED
);

CREATE TABLE equipment_extension_order_growth_materials (
    extension_id UUID NOT NULL,
    user_id BIGINT NOT NULL,
    material_index INTEGER NOT NULL CHECK (material_index = 1),
    assortment_type INTEGER NOT NULL CHECK (assortment_type = 2501),
    equipment_id BIGINT NOT NULL CHECK (
        equipment_id IN (13001, 23001, 33001)),
    before_num INTEGER NOT NULL CHECK (before_num > 0),
    consumed_num INTEGER NOT NULL CHECK (consumed_num > 0),
    after_num INTEGER NOT NULL CHECK (after_num >= 0),
    PRIMARY KEY (extension_id, user_id, material_index),
    UNIQUE (extension_id, user_id),
    UNIQUE (extension_id, user_id, equipment_id),
    CONSTRAINT fk_equipment_extension_growth_material_order
        FOREIGN KEY (extension_id, user_id)
        REFERENCES equipment_extension_orders(extension_id, user_id)
        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT fk_equipment_extension_growth_material_inventory
        FOREIGN KEY (user_id, assortment_type, equipment_id)
        REFERENCES player_asset_balances(user_id, assortment_type, asset_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED,
    CHECK (after_num = before_num - consumed_num)
);

ALTER TABLE player_equipments
    ADD COLUMN consumed_by_extension_id UUID NULL,
    ADD COLUMN consumed_by_extension_material_index INTEGER NULL;

ALTER TABLE player_equipments
    DROP CONSTRAINT ck_player_equipments_consumption_pair,
    ADD CONSTRAINT ck_player_equipments_consumption_pair CHECK (
        (consumed_at IS NULL AND
         consumed_by_enhancement_id IS NULL AND
         consumed_by_enhancement_v2_id IS NULL AND
         consumed_by_enhancement_v2_material_index IS NULL AND
         consumed_by_extension_id IS NULL AND
         consumed_by_extension_material_index IS NULL) OR
        (consumed_at IS NOT NULL AND
         consumed_by_enhancement_id IS NOT NULL AND
         consumed_by_enhancement_v2_id IS NULL AND
         consumed_by_enhancement_v2_material_index IS NULL AND
         consumed_by_extension_id IS NULL AND
         consumed_by_extension_material_index IS NULL) OR
        (consumed_at IS NOT NULL AND
         consumed_by_enhancement_id IS NULL AND
         consumed_by_enhancement_v2_id IS NOT NULL AND
         consumed_by_enhancement_v2_material_index IS NOT NULL AND
         consumed_by_extension_id IS NULL AND
         consumed_by_extension_material_index IS NULL) OR
        (consumed_at IS NOT NULL AND
         consumed_by_enhancement_id IS NULL AND
         consumed_by_enhancement_v2_id IS NULL AND
         consumed_by_enhancement_v2_material_index IS NULL AND
         consumed_by_extension_id IS NOT NULL AND
         consumed_by_extension_material_index IS NOT NULL)),
    ADD CONSTRAINT fk_player_equipments_extension_consumption
        FOREIGN KEY (
            consumed_by_extension_id,
            user_id,
            consumed_by_extension_material_index,
            auth_id)
        REFERENCES equipment_extension_order_materials(
            extension_id,
            user_id,
            material_index,
            material_auth_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED;

CREATE FUNCTION validate_equipment_extension_order(
    checked_extension_id UUID,
    checked_user_id BIGINT,
    require_current_state BOOLEAN)
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
    expected equipment_extension_orders%ROWTYPE;
    actual_normal_count INTEGER;
    actual_consumed_normal INTEGER;
    minimum_normal_index INTEGER;
    maximum_normal_index INTEGER;
    actual_growth_count INTEGER;
    actual_growth_balances INTEGER;
    actual_growth_consumed INTEGER;
    minimum_growth_index INTEGER;
    maximum_growth_index INTEGER;
    stage JSONB;
    stage_index INTEGER := 0;
    stage_extended_count INTEGER;
    stage_level_cap INTEGER;
    stage_material_count INTEGER;
    stage_growth_material_only BOOLEAN;
    required_material_count_from_steps INTEGER := 0;
    required_growth_count_from_steps INTEGER := 0;
    previous_level_cap INTEGER;
BEGIN
    SELECT *
    INTO expected
    FROM equipment_extension_orders
    WHERE extension_id = checked_extension_id
      AND user_id = checked_user_id;

    IF NOT FOUND THEN
        RETURN;
    END IF;

    previous_level_cap := expected.before_level_cap;
    FOR stage IN
        SELECT value
        FROM jsonb_array_elements(expected.step_requirements_json)
    LOOP
        stage_index := stage_index + 1;
        IF jsonb_typeof(stage) <> 'object' OR
           jsonb_typeof(stage -> 'extended_count') <> 'number' OR
           jsonb_typeof(stage -> 'level_cap') <> 'number' OR
           jsonb_typeof(stage -> 'material_count') <> 'number' OR
           jsonb_typeof(stage -> 'growth_material_only') <> 'boolean' THEN
            RAISE EXCEPTION
                'equipment extension order % has an invalid step requirement snapshot',
                checked_extension_id
                USING ERRCODE = '23514';
        END IF;

        stage_extended_count := (stage ->> 'extended_count')::INTEGER;
        stage_level_cap := (stage ->> 'level_cap')::INTEGER;
        stage_material_count := (stage ->> 'material_count')::INTEGER;
        stage_growth_material_only :=
            (stage ->> 'growth_material_only')::BOOLEAN;
        IF stage_extended_count <> expected.before_extended_count + stage_index OR
           stage_level_cap <= previous_level_cap OR
           stage_material_count <= 0 THEN
            RAISE EXCEPTION
                'equipment extension order % has inconsistent step requirements',
                checked_extension_id
                USING ERRCODE = '23514';
        END IF;

        required_material_count_from_steps :=
            required_material_count_from_steps + stage_material_count;
        IF stage_growth_material_only THEN
            required_growth_count_from_steps :=
                required_growth_count_from_steps + stage_material_count;
        END IF;
        previous_level_cap := stage_level_cap;
    END LOOP;

    SELECT COUNT(*)::INTEGER,
           COUNT(equipment.auth_id)::INTEGER,
           MIN(material.material_index),
           MAX(material.material_index)
    INTO actual_normal_count,
         actual_consumed_normal,
         minimum_normal_index,
         maximum_normal_index
    FROM equipment_extension_order_materials AS material
    LEFT JOIN player_equipments AS equipment
      ON equipment.user_id = material.user_id
     AND equipment.auth_id = material.material_auth_id
     AND equipment.equipment_id = material.material_equipment_id
     AND material.material_equipment_id = expected.target_equipment_id
     AND equipment.status = 0
     AND equipment.level = material.before_level
     AND equipment.exp = material.before_exp
     AND equipment.extended_count = material.before_extended_count
     AND equipment.consumed_at IS NOT NULL
     AND equipment.consumed_by_enhancement_id IS NULL
     AND equipment.consumed_by_enhancement_v2_id IS NULL
     AND equipment.consumed_by_extension_id = material.extension_id
     AND equipment.consumed_by_extension_material_index = material.material_index
     AND equipment.warehouse_id IS NULL
     AND NOT EXISTS (
         SELECT 1
         FROM player_deck_position_equipments AS position
         WHERE position.user_id = equipment.user_id
           AND position.equipment_auth_id = equipment.auth_id)
    WHERE material.extension_id = checked_extension_id
      AND material.user_id = checked_user_id;

    SELECT COUNT(*)::INTEGER,
           COUNT(inventory.asset_id)::INTEGER,
           COALESCE(SUM(material.consumed_num), 0)::INTEGER,
           MIN(material.material_index),
           MAX(material.material_index)
    INTO actual_growth_count,
         actual_growth_balances,
         actual_growth_consumed,
         minimum_growth_index,
         maximum_growth_index
    FROM equipment_extension_order_growth_materials AS material
    LEFT JOIN player_asset_balances AS inventory
      ON inventory.user_id = material.user_id
     AND inventory.assortment_type = material.assortment_type
     AND inventory.asset_id = material.equipment_id
     AND (NOT require_current_state OR inventory.amount = material.after_num)
    WHERE material.extension_id = checked_extension_id
      AND material.user_id = checked_user_id;

    IF stage_index <> expected.after_extended_count - expected.before_extended_count OR
       previous_level_cap <> expected.after_level_cap OR
       required_material_count_from_steps <> expected.required_material_count OR
       required_growth_count_from_steps <> expected.required_growth_material_count OR
       actual_normal_count <> expected.normal_material_count OR
       actual_consumed_normal <> expected.normal_material_count OR
       (expected.normal_material_count = 0 AND
        (minimum_normal_index IS NOT NULL OR maximum_normal_index IS NOT NULL)) OR
       (expected.normal_material_count > 0 AND
        (minimum_normal_index <> 1 OR
         maximum_normal_index <> expected.normal_material_count)) OR
       actual_growth_balances <> actual_growth_count OR
       actual_growth_consumed <> expected.growth_material_count OR
       (expected.growth_material_count = 0 AND actual_growth_count <> 0) OR
       (expected.growth_material_count > 0 AND
        (actual_growth_count <> 1 OR
         minimum_growth_index <> 1 OR
         maximum_growth_index <> 1)) OR
       (expected.growth_material_count > 0 AND NOT EXISTS (
            SELECT 1
            FROM player_asset_transactions AS asset_transaction
            JOIN equipment_extension_order_growth_materials AS growth_material
              ON growth_material.extension_id = expected.extension_id
             AND growth_material.user_id = expected.user_id
            JOIN player_asset_ledger AS asset_ledger
              ON asset_ledger.user_id = asset_transaction.user_id
             AND asset_ledger.source_key =
                 'asset_transaction:' || asset_transaction.operation_key || ':0'
             AND asset_ledger.source_kind = 'equipment_extension'
             AND asset_ledger.source_id = expected.target_equipment_id
             AND asset_ledger.assortment_type = 2501
             AND asset_ledger.asset_id = growth_material.equipment_id
             AND asset_ledger.delta = -expected.growth_material_count
            WHERE asset_transaction.user_id = expected.user_id
              AND asset_transaction.operation_key =
                  expected.growth_asset_operation_key
              AND asset_transaction.request_fingerprint =
                  expected.request_fingerprint
              AND asset_transaction.source_kind = 'equipment_extension'
              AND asset_transaction.source_id = expected.target_equipment_id
              AND (
                  SELECT COUNT(*)
                  FROM jsonb_array_elements(COALESCE(
                      asset_transaction.before_assets_json::jsonb ->
                          'GrowthEquipments',
                      '[]'::jsonb)) AS snapshot(item)
                  WHERE (snapshot.item ->> 'EquipmentId')::BIGINT =
                            growth_material.equipment_id) = 1
              AND EXISTS (
                  SELECT 1
                  FROM jsonb_array_elements(COALESCE(
                      asset_transaction.before_assets_json::jsonb ->
                          'GrowthEquipments',
                      '[]'::jsonb)) AS snapshot(item)
                  WHERE (snapshot.item ->> 'EquipmentId')::BIGINT =
                            growth_material.equipment_id
                    AND (snapshot.item ->> 'Amount')::INTEGER =
                            growth_material.before_num)
              AND (
                  SELECT COUNT(*)
                  FROM jsonb_array_elements(COALESCE(
                      asset_transaction.after_assets_json::jsonb ->
                          'GrowthEquipments',
                      '[]'::jsonb)) AS snapshot(item)
                  WHERE (snapshot.item ->> 'EquipmentId')::BIGINT =
                            growth_material.equipment_id) = 1
              AND EXISTS (
                  SELECT 1
                  FROM jsonb_array_elements(COALESCE(
                      asset_transaction.after_assets_json::jsonb ->
                          'GrowthEquipments',
                      '[]'::jsonb)) AS snapshot(item)
                  WHERE (snapshot.item ->> 'EquipmentId')::BIGINT =
                            growth_material.equipment_id
                    AND (snapshot.item ->> 'Amount')::INTEGER =
                            growth_material.after_num))) OR
       (require_current_state AND NOT EXISTS (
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
              AND target.warehouse_id IS NULL)) OR
       EXISTS (
            SELECT 1
            FROM equipment_extension_order_materials AS material
            WHERE material.extension_id = expected.extension_id
              AND material.user_id = expected.user_id
              AND material.material_auth_id = expected.base_auth_id) THEN
        RAISE EXCEPTION
            'equipment extension order % has inconsistent target or material lines',
            checked_extension_id
            USING ERRCODE = '23514';
    END IF;
END;
$$;

CREATE FUNCTION validate_equipment_extension_order_trigger()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF TG_OP <> 'DELETE' THEN
        PERFORM validate_equipment_extension_order(
            NEW.extension_id,
            NEW.user_id,
            TG_TABLE_NAME = 'equipment_extension_orders' AND TG_OP = 'INSERT');
    END IF;
    IF TG_OP = 'DELETE' THEN
        PERFORM validate_equipment_extension_order(
            OLD.extension_id,
            OLD.user_id,
            FALSE);
    ELSIF TG_OP = 'UPDATE' AND
          (NEW.extension_id IS DISTINCT FROM OLD.extension_id OR
           NEW.user_id IS DISTINCT FROM OLD.user_id) THEN
        PERFORM validate_equipment_extension_order(
            OLD.extension_id,
            OLD.user_id,
            FALSE);
    END IF;
    RETURN NULL;
END;
$$;

CREATE CONSTRAINT TRIGGER ck_equipment_extension_order_lines
AFTER INSERT OR UPDATE OR DELETE ON equipment_extension_orders
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_extension_order_trigger();

CREATE CONSTRAINT TRIGGER ck_equipment_extension_material_lines
AFTER INSERT OR UPDATE OR DELETE ON equipment_extension_order_materials
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_extension_order_trigger();

CREATE CONSTRAINT TRIGGER ck_equipment_extension_growth_material_lines
AFTER INSERT OR UPDATE OR DELETE ON equipment_extension_order_growth_materials
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_extension_order_trigger();

CREATE FUNCTION validate_equipment_extension_consumption_trigger()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF TG_OP IN ('INSERT', 'UPDATE') AND
       NEW.consumed_by_extension_id IS NOT NULL THEN
        PERFORM validate_equipment_extension_order(
            NEW.consumed_by_extension_id,
            NEW.user_id,
            FALSE);
    END IF;
    IF TG_OP = 'DELETE' AND OLD.consumed_by_extension_id IS NOT NULL THEN
        PERFORM validate_equipment_extension_order(
            OLD.consumed_by_extension_id,
            OLD.user_id,
            FALSE);
    ELSIF TG_OP = 'UPDATE' AND
          OLD.consumed_by_extension_id IS NOT NULL AND
          (NEW.consumed_by_extension_id IS DISTINCT FROM
               OLD.consumed_by_extension_id OR
           NEW.consumed_by_extension_material_index IS DISTINCT FROM
               OLD.consumed_by_extension_material_index) THEN
        PERFORM validate_equipment_extension_order(
            OLD.consumed_by_extension_id,
            OLD.user_id,
            FALSE);
    END IF;
    RETURN NULL;
END;
$$;

CREATE CONSTRAINT TRIGGER ck_player_equipment_extension_consumption
AFTER INSERT OR UPDATE OR DELETE ON player_equipments
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_extension_consumption_trigger();
