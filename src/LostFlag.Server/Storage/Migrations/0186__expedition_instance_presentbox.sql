-- Original drawing rows remain authoritative while individually selectable in the inbox.
CREATE TABLE player_expedition_presents (
    slot_id INTEGER PRIMARY KEY REFERENCES player_present_inbox(slot_id),
    user_id BIGINT NOT NULL REFERENCES players(user_id),
    expedition_auth_id BIGINT NOT NULL,
    released_at TIMESTAMPTZ NULL,
    UNIQUE(user_id,expedition_auth_id),
    FOREIGN KEY(user_id,expedition_auth_id) REFERENCES player_expeditions(user_id,auth_id)
);
CREATE INDEX ix_player_expedition_presents_pending_user
    ON player_expedition_presents(user_id,slot_id) WHERE released_at IS NULL;
ALTER TABLE player_present_inbox DROP CONSTRAINT ck_player_present_inbox_supported_asset,
    ADD CONSTRAINT ck_player_present_inbox_supported_asset CHECK (
        (assortment_type IN (1002,1101,3201,5000,6000) AND asset_id=0) OR
        (assortment_type=2201 AND asset_id>0) OR
        (assortment_type=2501 AND asset_id IN
            (12001,22001,32001,13001,23001,33001,31383,31384,31026,21009,31027)) OR
        (assortment_type=10201 AND asset_id IN (100003,100006)) OR
        (source_kind='equipment_overflow' AND assortment_type=2501 AND asset_id>0 AND amount=1) OR
        (source_kind='expedition_overflow' AND assortment_type=2202 AND asset_id IN
            (13000001,13000002,13000003,13000007,13000008,13000009,13000029) AND amount=1)
    );

-- Keep currently visible offers and every running trip. A synthetic permanent
-- offer occupies one of the native five slots when it is available.
WITH users AS (SELECT DISTINCT user_id FROM player_expeditions), occupied AS (
    SELECT u.user_id,
        (SELECT COUNT(*) FROM player_expeditions e WHERE e.user_id=u.user_id AND (status IN(30,50) OR (status=20 AND drawing_item_id IS NULL))) running,
        CASE WHEN NOT EXISTS(SELECT 1 FROM player_expeditions p WHERE p.user_id=u.user_id
            AND p.auth_id=CASE WHEN u.user_id BETWEEN 1 AND 2147483647 THEN u.user_id ELSE 1 END
            AND p.status<>60) THEN 1 ELSE 0 END permanent
    FROM users u
), ranked AS (
    SELECT e.user_id,e.auth_id,ROW_NUMBER() OVER(PARTITION BY e.user_id ORDER BY e.position,e.auth_id) rn,
        GREATEST(0,5-o.running-o.permanent) slots
    FROM player_expeditions e JOIN occupied o USING(user_id)
    WHERE e.status=20 AND e.drawing_item_id IS NOT NULL
)
UPDATE player_expeditions e SET capacity_overflow=(r.rn>r.slots)
FROM ranked r WHERE e.user_id=r.user_id AND e.auth_id=r.auth_id;

WITH gifts AS (
    INSERT INTO player_present_inbox(user_id,delivery_key,delivery_fingerprint,source_kind,source_id,
        assortment_type,asset_id,amount,message,posted_at,expires_at,state,created_at)
    SELECT user_id,'expedition-overflow:'||auth_id,
        md5('expedition-overflow:'||auth_id)||md5('original:'||auth_id),'expedition_overflow',auth_id,
        2202,drawing_item_id,1,'远征栏已满，整理空位后可选择领取此绘马。原委托与有效期保持。',
        LEAST(received_at,order_available_at-INTERVAL '1 second'),order_available_at,
        CASE WHEN order_available_at<=NOW() THEN 'expired' ELSE 'pending' END,NOW()
    FROM player_expeditions WHERE status=20 AND drawing_item_id IS NOT NULL AND capacity_overflow
    RETURNING slot_id,user_id,source_id
)
INSERT INTO player_expedition_presents(slot_id,user_id,expedition_auth_id)
SELECT slot_id,user_id,source_id FROM gifts;
