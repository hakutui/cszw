SET LOCAL lock_timeout = '5s';

ALTER TABLE player_present_inbox DROP CONSTRAINT ck_player_present_inbox_supported_asset,
    ADD CONSTRAINT ck_player_present_inbox_supported_asset CHECK (
        (assortment_type IN (1002,1101,3201,5000,6000) AND asset_id=0) OR
        (assortment_type=2201 AND asset_id>0) OR
        (assortment_type=2102 AND asset_id BETWEEN 1 AND 2147483647 AND amount=1) OR
        (assortment_type=2501 AND asset_id IN
            (12001,22001,32001,13001,23001,33001,31383,31384,31026,21009,31027)) OR
        (assortment_type=10201 AND asset_id IN (100003,100006)) OR
        (source_kind='equipment_overflow' AND assortment_type=2501 AND asset_id>0 AND amount=1) OR
        (source_kind='expedition_overflow' AND assortment_type=2202 AND asset_id IN
            (13000001,13000002,13000003,13000007,13000008,13000009,13000029) AND amount=1)
    );
