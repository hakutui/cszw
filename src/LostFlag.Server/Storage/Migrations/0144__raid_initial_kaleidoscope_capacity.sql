SET LOCAL lock_timeout = '5s';

-- Historical native-game Wiki: initial decoration cost 30, with additional
-- capacity granted by the event-specific recovered combination effects.
ALTER TABLE player_raid_kaleidoscopes ALTER COLUMN max_cost SET DEFAULT 30;
UPDATE player_raid_kaleidoscopes SET max_cost=30 WHERE max_cost=0;
