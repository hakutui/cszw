SET LOCAL lock_timeout = '5s';

-- Native UpdateRaidPieceData/UpdateTotalWarPieceData removes status 0 rows.
ALTER TABLE player_raid_pieces ALTER COLUMN status SET DEFAULT 1;
ALTER TABLE player_totalwar_pieces ALTER COLUMN status SET DEFAULT 1;
UPDATE player_raid_pieces SET status=1 WHERE disposed_at IS NULL AND status=0;
UPDATE player_totalwar_pieces SET status=1 WHERE disposed_at IS NULL AND status=0;
UPDATE player_raid_pieces SET status=0 WHERE disposed_at IS NOT NULL;
UPDATE player_totalwar_pieces SET status=0 WHERE disposed_at IS NOT NULL;
-- Wiki: each trace contributes its rarity to the assessment score.
UPDATE player_raid_pieces SET assessment_score=rarity WHERE assessment_score=0;
UPDATE player_totalwar_pieces SET assessment_score=rarity WHERE assessment_score=0;
