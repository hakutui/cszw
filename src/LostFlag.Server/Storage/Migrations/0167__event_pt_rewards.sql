SET LOCAL lock_timeout = '5s';

-- Event recruitment compensation: native-rank characters and ordinary mirrors.
-- Mirror rewards use the existing transactional present-box instance path.
ALTER TABLE player_present_inbox
    DROP CONSTRAINT ck_player_present_inbox_supported_asset,
    ADD CONSTRAINT ck_player_present_inbox_supported_asset CHECK (
        (assortment_type IN (1002,1101,3201,5000,6000) AND asset_id = 0) OR
        (assortment_type = 2201 AND asset_id > 0) OR
        (assortment_type = 2501 AND
         asset_id IN (12001,22001,32001,13001,23001,33001,31383,31384,31026,21009,31027)) OR
        (assortment_type = 10201 AND asset_id IN (100003,100006))
    );
