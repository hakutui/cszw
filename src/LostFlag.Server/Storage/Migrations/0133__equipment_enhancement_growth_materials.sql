SET LOCAL lock_timeout = '5s';

-- 0063 introduced the v2 enhancement order with at least one ordinary equipment
-- instance. Native requests may instead spend quantity-based growth equipment
-- (研镜), or mix both sources, so the ordinary side must allow an empty array.
DO $$
DECLARE
    constraint_name TEXT;
BEGIN
    FOR constraint_name IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'equipment_enhancement_v2_orders'::regclass
          AND contype = 'c'
          AND conkey = ARRAY[(
              SELECT attnum
              FROM pg_attribute
              WHERE attrelid = 'equipment_enhancement_v2_orders'::regclass
                AND attname = 'material_auth_ids_json')]::SMALLINT[]
    LOOP
        EXECUTE format(
            'ALTER TABLE equipment_enhancement_v2_orders DROP CONSTRAINT %I',
            constraint_name);
    END LOOP;

    FOR constraint_name IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'equipment_enhancement_v2_orders'::regclass
          AND contype = 'c'
          AND conkey = ARRAY[(
              SELECT attnum
              FROM pg_attribute
              WHERE attrelid = 'equipment_enhancement_v2_orders'::regclass
                AND attname = 'material_count')]::SMALLINT[]
    LOOP
        EXECUTE format(
            'ALTER TABLE equipment_enhancement_v2_orders DROP CONSTRAINT %I',
            constraint_name);
    END LOOP;
END
$$;

ALTER TABLE equipment_enhancement_v2_orders
    ADD COLUMN growth_asset_operation_key TEXT NULL CHECK (
        growth_asset_operation_key IS NULL OR
        char_length(growth_asset_operation_key) BETWEEN 1 AND 128),
    -- Keep zero as the rolling-upgrade value for ordinary-only writers that do
    -- not know about the new column yet.
    ADD COLUMN growth_material_count INTEGER NOT NULL DEFAULT 0;

ALTER TABLE equipment_enhancement_v2_orders
    ADD CONSTRAINT ck_equipment_enhancement_v2_material_auth_ids CHECK (
        jsonb_typeof(material_auth_ids_json) = 'array' AND
        jsonb_array_length(material_auth_ids_json) BETWEEN 0 AND 100),
    ADD CONSTRAINT ck_equipment_enhancement_v2_material_count CHECK (
        material_count BETWEEN 0 AND 100),
    ADD CONSTRAINT ck_equipment_enhancement_v2_growth_material_count CHECK (
        growth_material_count BETWEEN 0 AND 100),
    ADD CONSTRAINT ck_equipment_enhancement_v2_total_material_count CHECK (
        material_count + growth_material_count BETWEEN 1 AND 100),
    ADD CONSTRAINT ck_equipment_enhancement_v2_growth_asset_pair CHECK (
        (growth_material_count = 0 AND growth_asset_operation_key IS NULL) OR
        (growth_material_count > 0 AND growth_asset_operation_key IS NOT NULL)),
    ADD CONSTRAINT uq_equipment_enhancement_v2_growth_asset_transaction
        UNIQUE (user_id, growth_asset_operation_key),
    ADD CONSTRAINT fk_equipment_enhancement_v2_growth_asset_transaction
        FOREIGN KEY (user_id, growth_asset_operation_key)
        REFERENCES player_asset_transactions(user_id, operation_key)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED;

CREATE TABLE equipment_enhancement_v2_order_growth_materials (
    enhancement_id UUID NOT NULL,
    user_id BIGINT NOT NULL,
    material_index INTEGER NOT NULL CHECK (material_index BETWEEN 1 AND 3),
    assortment_type INTEGER NOT NULL CHECK (assortment_type = 2501),
    equipment_id BIGINT NOT NULL CHECK (
        equipment_id IN (12001, 22001, 32001)),
    before_num INTEGER NOT NULL CHECK (before_num > 0),
    consumed_num INTEGER NOT NULL CHECK (consumed_num > 0),
    after_num INTEGER NOT NULL CHECK (after_num >= 0),
    material_exp INTEGER NOT NULL CHECK (
        (equipment_id = 12001 AND material_exp = 40) OR
        (equipment_id = 22001 AND material_exp = 150) OR
        (equipment_id = 32001 AND material_exp = 500)),
    PRIMARY KEY (enhancement_id, user_id, material_index),
    UNIQUE (enhancement_id, user_id, equipment_id),
    CONSTRAINT fk_equipment_enhancement_v2_growth_material_order
        FOREIGN KEY (enhancement_id, user_id)
        REFERENCES equipment_enhancement_v2_orders(enhancement_id, user_id)
        ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT fk_equipment_enhancement_v2_growth_material_inventory
        FOREIGN KEY (user_id, assortment_type, equipment_id)
        REFERENCES player_asset_balances(user_id, assortment_type, asset_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED,
    CHECK (after_num = before_num - consumed_num)
);

CREATE OR REPLACE FUNCTION validate_equipment_enhancement_v2_order(
    checked_enhancement_id UUID,
    checked_user_id BIGINT)
RETURNS VOID
LANGUAGE plpgsql
AS $$
DECLARE
    expected equipment_enhancement_v2_orders%ROWTYPE;
    actual_normal_count INTEGER;
    actual_auth_ids JSONB;
    actual_normal_exp INTEGER;
    actual_consumed_normal INTEGER;
    minimum_normal_index INTEGER;
    maximum_normal_index INTEGER;
    actual_growth_kind_count INTEGER;
    actual_growth_consumed INTEGER;
    actual_growth_exp INTEGER;
    minimum_growth_index INTEGER;
    maximum_growth_index INTEGER;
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
    INTO actual_normal_count,
         actual_auth_ids,
         actual_normal_exp,
         actual_consumed_normal,
         minimum_normal_index,
         maximum_normal_index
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
     AND equipment.consumed_by_enhancement_v2_material_index = material.material_index
    WHERE material.enhancement_id = checked_enhancement_id
      AND material.user_id = checked_user_id;

    SELECT COUNT(*)::INTEGER,
           COALESCE(SUM(material.consumed_num), 0)::INTEGER,
           COALESCE(SUM(material.consumed_num * material.material_exp), 0)::INTEGER,
           MIN(material.material_index),
           MAX(material.material_index)
    INTO actual_growth_kind_count,
         actual_growth_consumed,
         actual_growth_exp,
         minimum_growth_index,
         maximum_growth_index
    FROM equipment_enhancement_v2_order_growth_materials AS material
    WHERE material.enhancement_id = checked_enhancement_id
      AND material.user_id = checked_user_id;

    IF actual_normal_count <> expected.material_count OR
       actual_auth_ids <> expected.material_auth_ids_json OR
       actual_consumed_normal <> expected.material_count OR
       (expected.material_count = 0 AND
        (minimum_normal_index IS NOT NULL OR maximum_normal_index IS NOT NULL)) OR
       (expected.material_count > 0 AND
        (minimum_normal_index <> 1 OR
         maximum_normal_index <> expected.material_count)) OR
       actual_growth_consumed <> expected.growth_material_count OR
       (expected.growth_material_count = 0 AND
        (actual_growth_kind_count <> 0 OR
         minimum_growth_index IS NOT NULL OR
         maximum_growth_index IS NOT NULL)) OR
       (expected.growth_material_count > 0 AND
        (actual_growth_kind_count NOT BETWEEN 1 AND 3 OR
         minimum_growth_index <> 1 OR
         maximum_growth_index <> actual_growth_kind_count)) OR
       actual_normal_exp + actual_growth_exp <> expected.offered_exp OR
       (expected.growth_material_count > 0 AND NOT EXISTS (
            SELECT 1
            FROM player_asset_transactions AS asset_transaction
            WHERE asset_transaction.user_id = expected.user_id
              AND asset_transaction.operation_key = expected.growth_asset_operation_key
              AND asset_transaction.request_fingerprint = expected.request_fingerprint
              AND asset_transaction.source_kind = 'equipment_enhancement'
              AND asset_transaction.source_id = expected.target_equipment_id
              AND (
                  SELECT COUNT(*)
                  FROM player_asset_ledger AS asset_ledger
                  WHERE asset_ledger.user_id = asset_transaction.user_id
                    AND asset_ledger.source_key LIKE
                        'asset_transaction:' || asset_transaction.operation_key || ':%'
                    AND asset_ledger.source_kind = 'equipment_enhancement'
                    AND asset_ledger.source_id = expected.target_equipment_id
                    AND asset_ledger.assortment_type = 2501) = actual_growth_kind_count
              AND NOT EXISTS (
                  SELECT 1
                  FROM equipment_enhancement_v2_order_growth_materials AS growth_material
                  WHERE growth_material.enhancement_id = expected.enhancement_id
                    AND growth_material.user_id = expected.user_id
                    AND (
                        NOT EXISTS (
                            SELECT 1
                            FROM player_asset_ledger AS asset_ledger
                            WHERE asset_ledger.user_id = asset_transaction.user_id
                              AND asset_ledger.source_key =
                                  'asset_transaction:' || asset_transaction.operation_key || ':' ||
                                  (growth_material.material_index - 1)::TEXT
                              AND asset_ledger.source_kind = 'equipment_enhancement'
                              AND asset_ledger.source_id = expected.target_equipment_id
                              AND asset_ledger.assortment_type = 2501
                              AND asset_ledger.asset_id = growth_material.equipment_id
                              AND asset_ledger.delta = -growth_material.consumed_num) OR
                        (
                            SELECT COUNT(*)
                            FROM jsonb_array_elements(COALESCE(
                                asset_transaction.before_assets_json::jsonb ->
                                    'GrowthEquipments',
                                '[]'::jsonb)) AS snapshot(item)
                            WHERE (snapshot.item ->> 'EquipmentId')::BIGINT =
                                growth_material.equipment_id) <> 1 OR
                        NOT EXISTS (
                            SELECT 1
                            FROM jsonb_array_elements(COALESCE(
                                asset_transaction.before_assets_json::jsonb ->
                                    'GrowthEquipments',
                                '[]'::jsonb)) AS snapshot(item)
                            WHERE (snapshot.item ->> 'EquipmentId')::BIGINT =
                                      growth_material.equipment_id
                              AND (snapshot.item ->> 'Amount')::INTEGER =
                                      growth_material.before_num) OR
                        (
                            SELECT COUNT(*)
                            FROM jsonb_array_elements(COALESCE(
                                asset_transaction.after_assets_json::jsonb ->
                                    'GrowthEquipments',
                                '[]'::jsonb)) AS snapshot(item)
                            WHERE (snapshot.item ->> 'EquipmentId')::BIGINT =
                                growth_material.equipment_id) <> 1 OR
                        NOT EXISTS (
                            SELECT 1
                            FROM jsonb_array_elements(COALESCE(
                                asset_transaction.after_assets_json::jsonb ->
                                    'GrowthEquipments',
                                '[]'::jsonb)) AS snapshot(item)
                            WHERE (snapshot.item ->> 'EquipmentId')::BIGINT =
                                      growth_material.equipment_id
                              AND (snapshot.item ->> 'Amount')::INTEGER =
                                      growth_material.after_num))))) OR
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
            'equipment enhancement v2 order % has inconsistent material or asset lines',
            checked_enhancement_id
            USING ERRCODE = '23514';
    END IF;
END;
$$;

CREATE CONSTRAINT TRIGGER ck_equipment_enhancement_v2_growth_material_lines
AFTER INSERT OR UPDATE OR DELETE ON equipment_enhancement_v2_order_growth_materials
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_enhancement_v2_order_trigger();

CREATE FUNCTION validate_equipment_enhancement_v2_asset_transaction_trigger()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    affected RECORD;
BEGIN
    IF TG_OP <> 'DELETE' THEN
        FOR affected IN
            SELECT enhancement_id, user_id
            FROM equipment_enhancement_v2_orders
            WHERE user_id = NEW.user_id
              AND growth_asset_operation_key = NEW.operation_key
        LOOP
            PERFORM validate_equipment_enhancement_v2_order(
                affected.enhancement_id,
                affected.user_id);
        END LOOP;
    END IF;

    IF TG_OP <> 'INSERT' THEN
        FOR affected IN
            SELECT enhancement_id, user_id
            FROM equipment_enhancement_v2_orders
            WHERE user_id = OLD.user_id
              AND growth_asset_operation_key = OLD.operation_key
        LOOP
            PERFORM validate_equipment_enhancement_v2_order(
                affected.enhancement_id,
                affected.user_id);
        END LOOP;
    END IF;

    RETURN NULL;
END;
$$;

CREATE CONSTRAINT TRIGGER ck_equipment_enhancement_v2_asset_transaction
AFTER INSERT OR UPDATE OR DELETE ON player_asset_transactions
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_enhancement_v2_asset_transaction_trigger();

CREATE FUNCTION validate_equipment_enhancement_v2_asset_ledger_trigger()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    affected RECORD;
BEGIN
    IF TG_OP <> 'DELETE' AND NEW.source_kind = 'equipment_enhancement' THEN
        FOR affected IN
            SELECT enhancement_id, user_id
            FROM equipment_enhancement_v2_orders
            WHERE user_id = NEW.user_id
              AND NEW.source_key LIKE
                  'asset_transaction:' || growth_asset_operation_key || ':%'
        LOOP
            PERFORM validate_equipment_enhancement_v2_order(
                affected.enhancement_id,
                affected.user_id);
        END LOOP;
    END IF;

    IF TG_OP <> 'INSERT' AND OLD.source_kind = 'equipment_enhancement' THEN
        FOR affected IN
            SELECT enhancement_id, user_id
            FROM equipment_enhancement_v2_orders
            WHERE user_id = OLD.user_id
              AND OLD.source_key LIKE
                  'asset_transaction:' || growth_asset_operation_key || ':%'
        LOOP
            PERFORM validate_equipment_enhancement_v2_order(
                affected.enhancement_id,
                affected.user_id);
        END LOOP;
    END IF;

    RETURN NULL;
END;
$$;

CREATE CONSTRAINT TRIGGER ck_equipment_enhancement_v2_asset_ledger
AFTER INSERT OR UPDATE OR DELETE ON player_asset_ledger
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION validate_equipment_enhancement_v2_asset_ledger_trigger();
