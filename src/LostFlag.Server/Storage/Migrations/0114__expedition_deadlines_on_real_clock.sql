SET LOCAL lock_timeout = '5s';

-- Expedition deadlines used to be written on the 7.4.0 compatibility clock,
-- whose origin resets every time the server restarts. A trip
-- accepted before a restart therefore reappeared days in the future relative
-- to the new origin: the countdown widget cannot express more than 100 hours,
-- so it rendered 99:59:59 and the claim button never became available.
--
-- The endpoints now schedule on the real clock and project onto the
-- compatibility clock per response, so these three columns must be real
-- instants. Every stored row is realigned by the one interval we can recover
-- without knowing the origin it was written against: updated_at is a real
-- instant (the column defaults to now()), so shifting the row so that its
-- deadline lands there preserves the spacing between the three timestamps
-- while moving them onto the real clock.
--
-- A trip that was still running lands with an elapsed deadline and settles to
-- claimable on the next refresh. That is the intended outcome: its remaining
-- travel time was unrecoverable, and every such row had already been waiting
-- far longer than one trip length.
UPDATE player_expeditions
SET order_available_at = order_available_at + (updated_at - end_at),
    received_at = received_at + (updated_at - end_at),
    end_at = updated_at
WHERE end_at <> updated_at;
