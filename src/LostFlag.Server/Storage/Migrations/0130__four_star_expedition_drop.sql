SET LOCAL lock_timeout = '5s';

-- Allow the ordinary battle settlement path to materialize the four-star
-- expedition drawing item. Keep the launch-event mission branch introduced by
-- migration 0108 byte-for-byte equivalent apart from the added battle source.
ALTER TABLE player_expeditions
    DROP CONSTRAINT ck_player_expeditions_drop_source;

ALTER TABLE player_expeditions
    ADD CONSTRAINT ck_player_expeditions_drop_source CHECK (
        (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND
            drawing_item_id IS NULL AND source_mission_claim_id IS NULL) OR
        (source_ticket_id IS NOT NULL AND source_drop_ordinal > 0 AND
            drawing_item_id IN (13000001, 13000002, 13000003, 13000029) AND
            source_mission_claim_id IS NULL) OR
        (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND
            drawing_item_id = 13000003 AND source_mission_claim_id IS NOT NULL));

-- Deployment rollback guard: do not remove this migration while any
-- player_expeditions row sourced from drawing_item_id 13000029 exists, or while
-- any frozen battle drop snapshot contains a 13000029 grant that can still
-- materialize such a request. Preserve migrations 1-129 and forward-fix instead.
