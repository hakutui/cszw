-- Retain operation identity/status forever; only audited successful response bodies expire.
-- NOT VALID avoids a startup scan of historical text/TOAST; new updates are still checked.
ALTER TABLE player_operations ADD CONSTRAINT ck_operation_response_retention
CHECK (response_json IS DISTINCT FROM '{"$lostflag_operation_response_expired":1}'
    OR (state='completed' AND route IN ('specialized/raid_battle_skip','specialized/totalwar_commit_score_skip','specialized/raid_battle_finish','specialized/totalwar_commit_score','specialized/totalwar_shop_buy_item','specialized/totalwar_dispose_totalwar_pieces','specialized/totalwar_bulk_dispose','specialized/raid_dispose_raid_pieces','specialized_mission/reward_gain','character_mission/reward_gain','shop/buy_item','inventory/treasure_open'))) NOT VALID;
