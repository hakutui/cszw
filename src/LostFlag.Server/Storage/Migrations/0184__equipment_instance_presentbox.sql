-- Preserve original mirror instances while their inventory slot is held in the present box.
-- warehouse_id=1 is the existing unavailable-instance marker, not a restored warehouse UI.
CREATE TABLE player_equipment_presents (
    slot_id INTEGER PRIMARY KEY REFERENCES player_present_inbox(slot_id),
    user_id BIGINT NOT NULL REFERENCES players(user_id),
    equipment_auth_id INTEGER NOT NULL UNIQUE,
    released_at TIMESTAMPTZ NULL,
    FOREIGN KEY (user_id,equipment_auth_id) REFERENCES player_equipments(user_id,auth_id)
);
CREATE INDEX ix_player_equipment_presents_pending_user
    ON player_equipment_presents(user_id, slot_id) WHERE released_at IS NULL;

ALTER TABLE player_present_inbox DROP CONSTRAINT ck_player_present_inbox_supported_asset,
    ADD CONSTRAINT ck_player_present_inbox_supported_asset CHECK (
        (assortment_type IN (1002,1101,3201,5000,6000) AND asset_id=0) OR
        (assortment_type=2201 AND asset_id>0) OR
        (assortment_type=2501 AND asset_id IN
            (12001,22001,32001,13001,23001,33001,31383,31384,31026,21009,31027)) OR
        (assortment_type=10201 AND asset_id IN (100003,100006)) OR
        (source_kind='equipment_overflow' AND assortment_type=2501 AND asset_id>0 AND amount=1)
    );
