SET LOCAL lock_timeout = '5s';

-- Ledger keys are internal: asset_transaction:<operation-key>:<line-index>.
-- Split at the last colon so operation keys containing colons remain intact.
-- Match keys literally; underscores in operation keys are not LIKE wildcards.
CREATE FUNCTION equipment_enhancement_ledger_operation_key(source_key text)
RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT substring(source_key FROM '^asset_transaction:(.*):[^:]*$');
$$;

CREATE INDEX equipment_enhancement_ledger_operation
    ON player_asset_ledger(user_id,equipment_enhancement_ledger_operation_key(source_key))
    WHERE source_kind='equipment_enhancement' AND assortment_type=2501;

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
    actual_normal_exp BIGINT;
    actual_consumed_normal INTEGER;
    minimum_normal_index INTEGER;
    maximum_normal_index INTEGER;
    actual_growth_kind_count INTEGER;
    actual_growth_consumed BIGINT;
    actual_growth_exp BIGINT;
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
           COALESCE(SUM(material.material_exp::BIGINT), 0)::BIGINT,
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
           COALESCE(SUM(material.consumed_num::BIGINT), 0)::BIGINT,
           COALESCE(SUM(material.consumed_num::BIGINT * material.material_exp), 0)::BIGINT,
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
                    AND equipment_enhancement_ledger_operation_key(asset_ledger.source_key) =
                        asset_transaction.operation_key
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

-- Preserve deferred accounting checks for INSERT, UPDATE and DELETE, while
-- looking up one order through its existing unique operation-key index.
CREATE OR REPLACE FUNCTION validate_equipment_enhancement_v2_asset_ledger_trigger()
RETURNS TRIGGER LANGUAGE plpgsql AS $$
DECLARE affected RECORD;
BEGIN
    IF TG_OP <> 'DELETE' AND NEW.source_kind='equipment_enhancement' THEN
        FOR affected IN
            SELECT enhancement_id,user_id FROM equipment_enhancement_v2_orders
            WHERE user_id=NEW.user_id
              AND growth_asset_operation_key=equipment_enhancement_ledger_operation_key(NEW.source_key)
        LOOP
            PERFORM validate_equipment_enhancement_v2_order(affected.enhancement_id,affected.user_id);
        END LOOP;
    END IF;
    IF TG_OP <> 'INSERT' AND OLD.source_kind='equipment_enhancement' THEN
        FOR affected IN
            SELECT enhancement_id,user_id FROM equipment_enhancement_v2_orders
            WHERE user_id=OLD.user_id
              AND growth_asset_operation_key=equipment_enhancement_ledger_operation_key(OLD.source_key)
        LOOP
            PERFORM validate_equipment_enhancement_v2_order(affected.enhancement_id,affected.user_id);
        END LOOP;
    END IF;
    RETURN NULL;
END $$;
