ALTER TABLE normal_gacha_alpha_orders
    RENAME COLUMN draw_unit_ids_json TO draw_prizes_json;

ALTER TABLE normal_gacha_alpha_orders
    ADD COLUMN pool_revision TEXT NOT NULL
        DEFAULT 'lostflag-normal-gacha-alpha/v1'
        CHECK (char_length(pool_revision) BETWEEN 1 AND 120);

DO $migration$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM normal_gacha_alpha_orders
        WHERE jsonb_typeof(draw_prizes_json) IS DISTINCT FROM 'array'
    ) THEN
        RAISE EXCEPTION 'Legacy normal gacha draw snapshots are not arrays';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM normal_gacha_alpha_orders
        WHERE jsonb_array_length(draw_prizes_json) NOT IN (1, 10)
    ) THEN
        RAISE EXCEPTION 'Legacy normal gacha draw snapshots have invalid lengths';
    END IF;

    IF EXISTS (
        SELECT 1
        FROM normal_gacha_alpha_orders AS orders
        WHERE (
                SELECT COUNT(*)
                FROM normal_gacha_alpha_unit_acquisition_ledger AS ledger
                WHERE ledger.order_id = orders.order_id
              ) <> jsonb_array_length(orders.draw_prizes_json)
           OR EXISTS (
                SELECT 1
                FROM normal_gacha_alpha_unit_acquisition_ledger AS ledger
                WHERE ledger.order_id = orders.order_id
                  AND orders.draw_prizes_json -> ledger.draw_index
                        IS DISTINCT FROM to_jsonb(ledger.unit_id)
              )
    ) THEN
        RAISE EXCEPTION 'Legacy normal gacha orders disagree with their acquisition ledger';
    END IF;
END
$migration$;

WITH migrated_orders AS (
    SELECT ledger.order_id,
           jsonb_agg(
               jsonb_build_object(
                   'sourcePrizeId', 0,
                   'prizeKind', 0,
                   'rarity', 0,
                   'unitId', ledger.unit_id,
                   'characterVariationId', ledger.character_variation_id,
                   'equipmentId', 0,
                   'awardAnyType', 2102,
                   'awardAnyId', ledger.character_variation_id,
                   'awardAmount', 1)
               ORDER BY ledger.draw_index) AS draw_prizes,
           jsonb_agg(
               jsonb_build_object(
                   'drawIndex', ledger.draw_index,
                   'sourcePrizeId', 0,
                   'rarity', 0,
                   'unitId', ledger.unit_id,
                   'characterVariationId', ledger.character_variation_id,
                   'equipmentAuthId', NULL,
                   'equipmentId', NULL,
                   'kind', CASE ledger.acquisition_kind
                       WHEN 'unit' THEN 0
                       WHEN 'duplicate_segment' THEN 1
                   END,
                   'awardAnyType', ledger.award_any_type,
                   'awardAnyId', ledger.award_any_id,
                   'awardAmount', ledger.award_amount,
                   'duplicateConversionPolicy', ledger.conversion_policy)
               ORDER BY ledger.draw_index) AS prize_acquisitions
    FROM normal_gacha_alpha_unit_acquisition_ledger AS ledger
    GROUP BY ledger.order_id
)
UPDATE normal_gacha_alpha_orders AS orders
SET draw_prizes_json = migrated.draw_prizes,
    settlement_json = (
        (orders.settlement_json::jsonb - 'unitAcquisitions') ||
        jsonb_build_object(
            'poolRevision', 'lostflag-normal-gacha-alpha/v1',
            'prizeAcquisitions', migrated.prize_acquisitions)
    )::text
FROM migrated_orders AS migrated
WHERE migrated.order_id = orders.order_id;

DO $migration$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM normal_gacha_alpha_orders
        WHERE NOT (settlement_json::jsonb ? 'poolRevision')
           OR jsonb_typeof(settlement_json::jsonb -> 'prizeAcquisitions')
                IS DISTINCT FROM 'array'
           OR jsonb_typeof(draw_prizes_json) IS DISTINCT FROM 'array'
           OR jsonb_array_length(draw_prizes_json) NOT IN (1, 10)
    ) THEN
        RAISE EXCEPTION 'Legacy normal gacha orders could not be migrated to prize snapshots';
    END IF;
END
$migration$;

CREATE TABLE player_equipments (
    auth_id INTEGER GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    equipment_id INTEGER NOT NULL CHECK (equipment_id > 0),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status >= 0),
    level INTEGER NOT NULL DEFAULT 1 CHECK (level > 0),
    exp INTEGER NOT NULL DEFAULT 0 CHECK (exp >= 0),
    extended_count INTEGER NOT NULL DEFAULT 0 CHECK (extended_count >= 0),
    got_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, auth_id),
    UNIQUE (user_id, auth_id, equipment_id),
    CHECK (updated_at >= got_at)
);

CREATE INDEX ix_player_equipments_user_auth
    ON player_equipments (user_id, auth_id);

CREATE TABLE player_deck_position_equipments (
    user_id BIGINT NOT NULL,
    deck_id INTEGER NOT NULL,
    pos INTEGER NOT NULL,
    slot INTEGER NOT NULL CHECK (slot BETWEEN 1 AND 2),
    equipment_auth_id INTEGER NOT NULL,
    PRIMARY KEY (user_id, deck_id, pos, slot),
    UNIQUE (user_id, deck_id, equipment_auth_id),
    FOREIGN KEY (user_id, deck_id, pos)
        REFERENCES player_deck_positions(user_id, deck_id, pos) ON DELETE CASCADE,
    FOREIGN KEY (user_id, equipment_auth_id)
        REFERENCES player_equipments(user_id, auth_id) ON DELETE RESTRICT
);

CREATE INDEX ix_player_deck_position_equipments_user_auth
    ON player_deck_position_equipments (user_id, equipment_auth_id);

CREATE TABLE normal_gacha_alpha_prize_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    order_id UUID NOT NULL REFERENCES normal_gacha_alpha_orders(order_id)
        ON DELETE RESTRICT,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    draw_index INTEGER NOT NULL CHECK (draw_index BETWEEN 0 AND 9),
    source_prize_id BIGINT NULL CHECK (source_prize_id > 0),
    prize_kind TEXT NOT NULL
        CHECK (prize_kind IN ('unit', 'duplicate_segment', 'equipment')),
    rarity INTEGER NOT NULL CHECK (rarity BETWEEN 0 AND 3),
    unit_id INTEGER NULL CHECK (unit_id > 0),
    character_variation_id INTEGER NULL CHECK (character_variation_id > 0),
    equipment_auth_id INTEGER NULL,
    equipment_id INTEGER NULL CHECK (equipment_id > 0),
    award_any_type INTEGER NOT NULL CHECK (award_any_type IN (2102, 2201, 2501)),
    award_any_id BIGINT NOT NULL CHECK (award_any_id > 0),
    award_amount INTEGER NOT NULL CHECK (award_amount = 1),
    conversion_policy TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (order_id, draw_index),
    FOREIGN KEY (user_id, equipment_auth_id, equipment_id)
        REFERENCES player_equipments(user_id, auth_id, equipment_id) ON DELETE RESTRICT,
    CHECK (
        (source_prize_id IS NULL AND rarity = 0) OR
        (source_prize_id IS NOT NULL AND rarity BETWEEN 1 AND 3)
    ),
    CHECK (
        (prize_kind = 'unit' AND unit_id IS NOT NULL AND
         character_variation_id IS NOT NULL AND equipment_auth_id IS NULL AND
         equipment_id IS NULL AND award_any_type = 2102 AND
         conversion_policy IS NULL) OR
        (prize_kind = 'duplicate_segment' AND unit_id IS NOT NULL AND
         character_variation_id IS NOT NULL AND equipment_auth_id IS NULL AND
         equipment_id IS NULL AND award_any_type = 2201 AND
         conversion_policy = 'local_alpha_v1_non_official') OR
        (prize_kind = 'equipment' AND unit_id IS NULL AND
         character_variation_id IS NULL AND equipment_auth_id IS NOT NULL AND
         equipment_id IS NOT NULL AND award_any_type = 2501 AND
         award_any_id = equipment_id AND conversion_policy IS NULL)
    )
);

INSERT INTO normal_gacha_alpha_prize_ledger
    (order_id, user_id, draw_index, source_prize_id, prize_kind, rarity,
     unit_id, character_variation_id, equipment_auth_id, equipment_id,
     award_any_type, award_any_id, award_amount, conversion_policy, created_at)
SELECT order_id,
       user_id,
       draw_index,
       NULL,
       acquisition_kind,
       0,
       unit_id,
       character_variation_id,
       NULL,
       NULL,
       award_any_type,
       award_any_id,
       award_amount,
       conversion_policy,
       created_at
FROM normal_gacha_alpha_unit_acquisition_ledger;

CREATE INDEX ix_normal_gacha_alpha_prize_ledger_user_created
    ON normal_gacha_alpha_prize_ledger (user_id, created_at, ledger_id);
