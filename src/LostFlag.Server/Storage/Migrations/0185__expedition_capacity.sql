-- Overflow retains the exact drawing instance and its original expiry window.
ALTER TABLE player_expeditions ADD COLUMN capacity_overflow BOOLEAN NOT NULL DEFAULT FALSE;
CREATE INDEX ix_player_expeditions_live_drawing
    ON player_expeditions(user_id,received_at,auth_id)
    WHERE drawing_item_id IS NOT NULL AND status IN (20,30,50);
CREATE INDEX ix_player_expeditions_discard_notice
    ON player_expeditions(user_id,is_expired,position,auth_id) WHERE status=40;

WITH running AS (
    SELECT user_id,COUNT(*) AS count FROM player_expeditions
    WHERE status IN (30,50) AND drawing_item_id IS NOT NULL GROUP BY user_id
), ranked AS (
    SELECT e.user_id,e.auth_id,ROW_NUMBER() OVER
        (PARTITION BY e.user_id ORDER BY e.received_at,e.auth_id) >
        GREATEST(0,3000-COALESCE(r.count,0)) AS reserved
    FROM player_expeditions e LEFT JOIN running r ON r.user_id=e.user_id
    WHERE e.status=20 AND e.drawing_item_id IS NOT NULL
)
UPDATE player_expeditions e SET capacity_overflow=TRUE FROM ranked r
WHERE e.user_id=r.user_id AND e.auth_id=r.auth_id AND r.reserved;
