SET LOCAL lock_timeout = '5s';

ALTER TABLE equipment_enhancement_orders
    ADD COLUMN material_auth_id INTEGER NULL;

UPDATE equipment_enhancement_orders
SET material_auth_id = (material_auth_ids_json ->> 0)::INTEGER;

ALTER TABLE equipment_enhancement_orders
    ALTER COLUMN material_auth_id SET NOT NULL,
    ADD CONSTRAINT ck_equipment_enhancement_orders_material_auth_id
        CHECK (material_auth_id > 0),
    ADD CONSTRAINT ck_equipment_enhancement_orders_distinct_instances
        CHECK (base_auth_id <> material_auth_id),
    ADD CONSTRAINT ux_equipment_enhancement_orders_material_identity
        UNIQUE (enhancement_id, user_id, material_auth_id);

ALTER TABLE equipment_enhancement_orders
    DROP CONSTRAINT equipment_enhancement_orders_material_auth_ids_json_check,
    ADD CONSTRAINT ck_equipment_enhancement_orders_material_json
        CHECK (material_auth_ids_json = jsonb_build_array(material_auth_id));

ALTER TABLE player_equipments
    DROP CONSTRAINT fk_player_equipments_enhancement_consumption;

ALTER TABLE equipment_enhancement_orders
    DROP CONSTRAINT equipment_enhancement_orders_user_id_base_auth_id_fkey,
    ADD CONSTRAINT fk_equipment_enhancement_orders_target
        FOREIGN KEY (user_id, base_auth_id)
        REFERENCES player_equipments(user_id, auth_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE player_equipments
    ADD CONSTRAINT fk_player_equipments_enhancement_consumption
        FOREIGN KEY (consumed_by_enhancement_id, user_id, auth_id)
        REFERENCES equipment_enhancement_orders(
            enhancement_id, user_id, material_auth_id)
        ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED;
