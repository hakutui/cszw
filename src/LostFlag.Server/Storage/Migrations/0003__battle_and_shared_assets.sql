-- Populate externally before accepting gameplay. Catalog rows are immutable while in use.
CREATE TABLE IF NOT EXISTS catalog_stages (
    stage_id INTEGER PRIMARY KEY CHECK (stage_id > 0),
    event_group_id INTEGER CHECK (event_group_id > 0),
    UNIQUE (stage_id, event_group_id)
);

CREATE TABLE IF NOT EXISTS player_battle_stamina (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE,
    max_stamina INTEGER NOT NULL CHECK (max_stamina = 100),
    current_stamina INTEGER NOT NULL CHECK (current_stamina >= 0),
    reserved_stamina INTEGER NOT NULL DEFAULT 0 CHECK (reserved_stamina >= 0),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CHECK (reserved_stamina <= current_stamina)
);

CREATE TABLE IF NOT EXISTS battle_tickets (
    ticket_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    session_fingerprint TEXT NOT NULL,
    stage_id INTEGER NOT NULL
        CONSTRAINT ck_battle_tickets_stage_id
        CHECK (stage_id > 0),
    deck_json JSONB NOT NULL,
    request_fingerprint TEXT NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    stamina_cost INTEGER NOT NULL
        CONSTRAINT ck_battle_tickets_stamina_cost
        CHECK (stamina_cost BETWEEN 0 AND 21),
    event_group_id INTEGER NULL,
    event_point_delta INTEGER NOT NULL DEFAULT 0,
    reward_user_exp INTEGER NOT NULL DEFAULT 0 CHECK (reward_user_exp >= 0),
    first_clear_reward_user_exp INTEGER NOT NULL DEFAULT 0
        CHECK (first_clear_reward_user_exp >= 0),
    reward_unit_exp INTEGER NOT NULL DEFAULT 0 CHECK (reward_unit_exp >= 0),
    reward_skill_point INTEGER NOT NULL DEFAULT 0 CHECK (reward_skill_point >= 0),
    state TEXT NOT NULL CHECK (state IN ('active', 'completed', 'expired')),
    completed_request_fingerprint TEXT NULL,
    completed_response_json TEXT NULL,
    completed_at TIMESTAMPTZ NULL,
    expired_at TIMESTAMPTZ NULL,
    CHECK (
        (state = 'active' AND completed_request_fingerprint IS NULL AND
         completed_response_json IS NULL AND completed_at IS NULL) OR
        (state = 'completed' AND completed_request_fingerprint IS NOT NULL AND
         completed_response_json IS NOT NULL AND completed_at IS NOT NULL) OR
        state = 'expired')
);

DROP INDEX IF EXISTS ux_battle_tickets_active_session;

CREATE INDEX IF NOT EXISTS ix_battle_tickets_session_history
    ON battle_tickets (user_id, session_fingerprint, started_at DESC);

CREATE TABLE IF NOT EXISTS player_stage_progress (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    stage_id INTEGER NOT NULL
        CONSTRAINT ck_player_stage_progress_stage_id
        CHECK (stage_id > 0),
    clear_count INTEGER NOT NULL DEFAULT 0 CHECK (clear_count >= 0),
    is_cleared BOOLEAN NOT NULL DEFAULT FALSE,
    mission_mask INTEGER NOT NULL DEFAULT 0,
    first_cleared_at TIMESTAMPTZ NULL,
    last_cleared_at TIMESTAMPTZ NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, stage_id),
    CHECK (
        (NOT is_cleared AND clear_count = 0 AND first_cleared_at IS NULL) OR
        (is_cleared AND clear_count > 0 AND first_cleared_at IS NOT NULL))
);

CREATE TABLE IF NOT EXISTS player_event_progress (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    event_group_id INTEGER NOT NULL CHECK (event_group_id BETWEEN 1 AND 5),
    event_point BIGINT NOT NULL DEFAULT 0 CHECK (event_point >= 0),
    total_event_point BIGINT NOT NULL DEFAULT 0 CHECK (total_event_point >= event_point),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, event_group_id)
);

CREATE TABLE IF NOT EXISTS event_point_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    ticket_id UUID NOT NULL UNIQUE REFERENCES battle_tickets(ticket_id) ON DELETE RESTRICT,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    event_group_id INTEGER NOT NULL CHECK (event_group_id BETWEEN 1 AND 5),
    stage_id INTEGER NOT NULL,
    source_kind TEXT NOT NULL CHECK (source_kind = 'stage_clear'),
    base_points INTEGER NOT NULL CHECK (base_points > 0),
    created_at TIMESTAMPTZ NOT NULL
);

CREATE TABLE IF NOT EXISTS battle_reward_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    ticket_id UUID NOT NULL REFERENCES battle_tickets(ticket_id) ON DELETE RESTRICT,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    stage_id INTEGER NOT NULL CHECK (stage_id > 0),
    source_kind TEXT NOT NULL,
    source_id BIGINT NOT NULL,
    assortment_type INTEGER NOT NULL,
    asset_id BIGINT NOT NULL,
    amount INTEGER NOT NULL CHECK (amount > 0),
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (ticket_id, source_kind, source_id, assortment_type, asset_id)
);

CREATE TABLE IF NOT EXISTS player_asset_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    source_key TEXT NOT NULL,
    ticket_id UUID NULL REFERENCES battle_tickets(ticket_id) ON DELETE RESTRICT,
    source_kind TEXT NOT NULL,
    source_id BIGINT NOT NULL,
    assortment_type INTEGER NOT NULL,
    asset_id BIGINT NOT NULL,
    delta BIGINT NOT NULL CHECK (delta <> 0),
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, source_key)
);

ALTER TABLE player_asset_ledger
    ADD COLUMN IF NOT EXISTS ticket_id UUID NULL;

CREATE TABLE IF NOT EXISTS player_asset_balances (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    assortment_type INTEGER NOT NULL,
    asset_id BIGINT NOT NULL,
    amount BIGINT NOT NULL CHECK (amount >= 0),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, assortment_type, asset_id)
);

ALTER TABLE player_asset_balances
    ADD COLUMN IF NOT EXISTS updated_at TIMESTAMPTZ NULL;
UPDATE player_asset_balances
SET updated_at = NOW()
WHERE updated_at IS NULL;
ALTER TABLE player_asset_balances
    ALTER COLUMN updated_at SET DEFAULT NOW();
ALTER TABLE player_asset_balances
    ALTER COLUMN updated_at SET NOT NULL;

CREATE TABLE IF NOT EXISTS player_asset_transactions (
    transaction_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_key TEXT NOT NULL,
    request_fingerprint TEXT NOT NULL,
    source_kind TEXT NOT NULL,
    source_id BIGINT NOT NULL,
    before_assets_json TEXT NOT NULL,
    after_assets_json TEXT NOT NULL,
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, operation_key)
);

CREATE TABLE IF NOT EXISTS player_unit_skills (
    user_id BIGINT NOT NULL,
    unit_id INTEGER NOT NULL,
    learning_type INTEGER NOT NULL CHECK (learning_type >= 0),
    skill_slot INTEGER NOT NULL CHECK (skill_slot > 0),
    skill_id INTEGER NOT NULL CHECK (skill_id > 0),
    skill_level INTEGER NOT NULL CHECK (skill_level > 0),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, unit_id, learning_type, skill_slot),
    FOREIGN KEY (user_id, unit_id)
        REFERENCES player_units (user_id, unit_id)
        ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS player_skill_transactions (
    transaction_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    request_fingerprint TEXT NOT NULL,
    operation TEXT NOT NULL,
    unit_id INTEGER NOT NULL,
    learning_type INTEGER NOT NULL,
    skill_slot INTEGER NOT NULL,
    skill_id INTEGER NOT NULL,
    before_level INTEGER NOT NULL,
    after_level INTEGER NOT NULL,
    use_skill_pt INTEGER NOT NULL,
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, request_fingerprint)
);

CREATE TABLE IF NOT EXISTS player_unit_exp_item_transactions (
    transaction_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    request_fingerprint TEXT NOT NULL,
    operation TEXT NOT NULL,
    unit_id INTEGER NOT NULL,
    item_id INTEGER NOT NULL CHECK (item_id > 0),
    item_count INTEGER NOT NULL CHECK (item_count > 0),
    before_level INTEGER NOT NULL CHECK (before_level > 0),
    before_exp INTEGER NOT NULL CHECK (before_exp >= 0),
    after_level INTEGER NOT NULL CHECK (after_level > 0),
    after_exp INTEGER NOT NULL CHECK (after_exp >= 0),
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, request_fingerprint)
);

CREATE TABLE IF NOT EXISTS player_unit_promotion_transactions (
    transaction_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    request_fingerprint TEXT NOT NULL,
    operation TEXT NOT NULL,
    unit_id INTEGER NOT NULL,
    before_promotion_level INTEGER NOT NULL CHECK (before_promotion_level >= 0),
    after_promotion_level INTEGER NOT NULL CHECK (after_promotion_level > 0),
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, request_fingerprint)
);

CREATE INDEX IF NOT EXISTS ix_player_stage_progress_cleared
    ON player_stage_progress (user_id, stage_id)
    WHERE is_cleared;
CREATE INDEX IF NOT EXISTS ix_event_point_ledger_user
    ON event_point_ledger (user_id, event_group_id, created_at, ledger_id);
CREATE INDEX IF NOT EXISTS ix_battle_reward_ledger_user
    ON battle_reward_ledger (user_id, created_at, ledger_id);
CREATE INDEX IF NOT EXISTS ix_player_asset_ledger_user
    ON player_asset_ledger (user_id, created_at, ledger_id);
CREATE INDEX IF NOT EXISTS ix_player_asset_transactions_user
    ON player_asset_transactions (user_id, created_at, transaction_id);
CREATE INDEX IF NOT EXISTS ix_player_unit_skills_user
    ON player_unit_skills (user_id, unit_id, learning_type, skill_slot);
CREATE INDEX IF NOT EXISTS ix_player_skill_transactions_user
    ON player_skill_transactions (user_id, created_at, transaction_id);
CREATE INDEX IF NOT EXISTS ix_player_unit_exp_item_transactions_user
    ON player_unit_exp_item_transactions (user_id, created_at, transaction_id);
CREATE INDEX IF NOT EXISTS ix_player_unit_promotion_transactions_user
    ON player_unit_promotion_transactions (user_id, created_at, transaction_id);

ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS event_group_id INTEGER NULL;
ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS event_point_delta INTEGER NOT NULL DEFAULT 0;
ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS reward_user_exp INTEGER NOT NULL DEFAULT 0;
ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS first_clear_reward_user_exp INTEGER NOT NULL DEFAULT 0;
ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS reward_unit_exp INTEGER NOT NULL DEFAULT 0;
ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS reward_skill_point INTEGER NOT NULL DEFAULT 0;

DO $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_battle_tickets_reward_shape'
          AND conrelid = 'battle_tickets'::regclass) THEN
        ALTER TABLE battle_tickets
            DROP CONSTRAINT ck_battle_tickets_reward_shape;
    END IF;
    ALTER TABLE battle_tickets
        ADD CONSTRAINT ck_battle_tickets_reward_shape
        CHECK (
            (reward_user_exp = 0 AND first_clear_reward_user_exp = 0 AND
             reward_unit_exp = 0 AND reward_skill_point = 0) OR
            (reward_user_exp > 0 AND first_clear_reward_user_exp > 0 AND
             reward_unit_exp > 0 AND reward_skill_point > 0));
END $$;

DO $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_battle_tickets_event_point_shape'
          AND conrelid = 'battle_tickets'::regclass) THEN
        ALTER TABLE battle_tickets
            DROP CONSTRAINT ck_battle_tickets_event_point_shape;
    END IF;
    ALTER TABLE battle_tickets
        ADD CONSTRAINT ck_battle_tickets_event_point_shape
        CHECK (
            (event_group_id IS NULL AND event_point_delta = 0) OR
            (event_group_id BETWEEN 1 AND 5 AND event_point_delta > 0));
END $$;

DO $$
DECLARE
    constraint_name TEXT;
BEGIN
    FOR constraint_name IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'battle_tickets'::regclass
          AND contype = 'c'
          AND (conname = 'ck_battle_tickets_stage_id' OR
               pg_get_constraintdef(oid) LIKE '%stage_id%')
    LOOP
        EXECUTE format(
            'ALTER TABLE battle_tickets DROP CONSTRAINT %I',
            constraint_name);
    END LOOP;

    ALTER TABLE battle_tickets
        ADD CONSTRAINT ck_battle_tickets_stage_id
        FOREIGN KEY (stage_id) REFERENCES catalog_stages(stage_id);

    FOR constraint_name IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'player_stage_progress'::regclass
          AND contype = 'c'
          AND (conname = 'ck_player_stage_progress_stage_id' OR
               pg_get_constraintdef(oid) LIKE '%stage_id%')
    LOOP
        EXECUTE format(
            'ALTER TABLE player_stage_progress DROP CONSTRAINT %I',
            constraint_name);
    END LOOP;

    ALTER TABLE player_stage_progress
        ADD CONSTRAINT ck_player_stage_progress_stage_id
        FOREIGN KEY (stage_id) REFERENCES catalog_stages(stage_id);

    FOR constraint_name IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'battle_reward_ledger'::regclass
          AND contype = 'c'
          AND pg_get_constraintdef(oid) LIKE '%stage_id%'
    LOOP
        EXECUTE format(
            'ALTER TABLE battle_reward_ledger DROP CONSTRAINT %I',
            constraint_name);
    END LOOP;

    ALTER TABLE battle_reward_ledger
        ADD CONSTRAINT ck_battle_reward_ledger_stage_id
        FOREIGN KEY (stage_id) REFERENCES catalog_stages(stage_id);
END $$;

UPDATE battle_tickets
SET reward_user_exp = 24,
    first_clear_reward_user_exp = 1000,
    reward_unit_exp = 24,
    reward_skill_point = 24
WHERE stage_id = 110110101
  AND reward_user_exp = 0
  AND first_clear_reward_user_exp = 0
  AND reward_unit_exp = 0
  AND reward_skill_point = 0;

DO $$
DECLARE
    constraint_name TEXT;
BEGIN
    FOR constraint_name IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'battle_tickets'::regclass
          AND contype = 'c'
          AND (conname = 'ck_battle_tickets_stamina_cost' OR
               pg_get_constraintdef(oid) LIKE '%stamina_cost%')
    LOOP
        EXECUTE format(
            'ALTER TABLE battle_tickets DROP CONSTRAINT %I',
            constraint_name);
    END LOOP;

    ALTER TABLE battle_tickets
        ADD CONSTRAINT ck_battle_tickets_stamina_cost
        CHECK (stamina_cost BETWEEN 0 AND 21);
END $$;

ALTER TABLE player_stage_progress
    ADD COLUMN IF NOT EXISTS mission_mask INTEGER;
UPDATE player_stage_progress
SET mission_mask = 0
WHERE mission_mask IS NULL;
ALTER TABLE player_stage_progress
    ALTER COLUMN mission_mask SET DEFAULT 0;
ALTER TABLE player_stage_progress
    ALTER COLUMN mission_mask SET NOT NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_player_stage_progress_mission_mask'
          AND conrelid = 'player_stage_progress'::regclass) THEN
        ALTER TABLE player_stage_progress
            ADD CONSTRAINT ck_player_stage_progress_mission_mask
            CHECK (mission_mask BETWEEN 0 AND 7);
    END IF;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conrelid = 'player_asset_ledger'::regclass
          AND confrelid = 'battle_tickets'::regclass
          AND contype = 'f') THEN
        ALTER TABLE player_asset_ledger
            ADD CONSTRAINT fk_player_asset_ledger_ticket
            FOREIGN KEY (ticket_id)
            REFERENCES battle_tickets(ticket_id)
            ON DELETE RESTRICT;
    END IF;
END $$;

WITH ranked_first_clear_tickets AS (
    SELECT
        progress.user_id,
        ticket.ticket_id,
        ROW_NUMBER() OVER (
            PARTITION BY progress.user_id, progress.stage_id
            ORDER BY ticket.completed_at, ticket.ticket_id) AS ticket_rank
    FROM player_stage_progress AS progress
    INNER JOIN battle_tickets AS ticket
        ON ticket.user_id = progress.user_id
       AND ticket.stage_id = progress.stage_id
       AND ticket.state = 'completed'
       AND ticket.completed_at IS NOT NULL
       AND ticket.completed_at <= progress.first_cleared_at
    WHERE progress.stage_id = 110110101
      AND progress.is_cleared
      AND progress.first_cleared_at IS NOT NULL
), corrected_first_clear_tickets AS (
    UPDATE battle_tickets AS ticket
    SET stamina_cost = 0
    FROM ranked_first_clear_tickets AS candidate
    WHERE candidate.ticket_rank = 1
      AND ticket.ticket_id = candidate.ticket_id
      AND ticket.stamina_cost = 6
    RETURNING ticket.user_id
)
UPDATE player_battle_stamina AS stamina
SET current_stamina = LEAST(stamina.max_stamina, stamina.current_stamina + 6),
    updated_at = NOW()
FROM corrected_first_clear_tickets AS corrected
WHERE stamina.user_id = corrected.user_id;

INSERT INTO player_battle_stamina
    (user_id, max_stamina, current_stamina, reserved_stamina)
SELECT DISTINCT ticket.user_id, 100, 100, 0
FROM battle_tickets AS ticket
WHERE ticket.state = 'active'
ON CONFLICT (user_id) DO NOTHING;

WITH ranked_active_tickets AS (
    SELECT
        ticket_id,
        ROW_NUMBER() OVER (
            PARTITION BY user_id
            ORDER BY started_at DESC, ticket_id DESC) AS active_rank
    FROM battle_tickets
    WHERE state = 'active'
)
UPDATE battle_tickets AS ticket
SET state = 'expired',
    expired_at = COALESCE(ticket.expired_at, NOW())
FROM ranked_active_tickets AS ranked
WHERE ticket.ticket_id = ranked.ticket_id
  AND ranked.active_rank > 1;

UPDATE battle_tickets AS ticket
SET state = 'expired',
    expired_at = COALESCE(ticket.expired_at, NOW())
FROM player_battle_stamina AS stamina
WHERE ticket.user_id = stamina.user_id
  AND ticket.state = 'active'
  AND stamina.current_stamina < ticket.stamina_cost;

UPDATE player_battle_stamina AS stamina
SET reserved_stamina = COALESCE((
        SELECT SUM(ticket.stamina_cost)::INTEGER
        FROM battle_tickets AS ticket
        WHERE ticket.user_id = stamina.user_id
          AND ticket.state = 'active'), 0),
    updated_at = NOW();

CREATE UNIQUE INDEX IF NOT EXISTS ux_battle_tickets_active_user
    ON battle_tickets (user_id)
    WHERE state = 'active';

WITH inserted_asset_ledger AS (
    INSERT INTO player_asset_ledger
        (user_id, source_key, ticket_id, source_kind, source_id,
         assortment_type, asset_id, delta, created_at)
    SELECT
        reward.user_id,
        'battle:' || reward.ticket_id::text || ':' || reward.source_kind || ':' ||
            reward.source_id::text || ':' || reward.assortment_type::text || ':' ||
            reward.asset_id::text,
        reward.ticket_id,
        reward.source_kind,
        reward.source_id,
        reward.assortment_type,
        reward.asset_id,
        reward.amount,
        reward.created_at
    FROM battle_reward_ledger AS reward
    WHERE
        (
            reward.stage_id = 110110101 OR
            reward.stage_id BETWEEN 5001101 AND 5001115 OR
            reward.stage_id BETWEEN 5002101 AND 5002109 OR
            reward.stage_id BETWEEN 5003101 AND 5003115 OR
            reward.stage_id BETWEEN 5004101 AND 5004109 OR
            reward.stage_id BETWEEN 5005101 AND 5005115
        ) AND (
            (reward.source_kind = 'stage' AND reward.source_id = reward.stage_id AND
             reward.assortment_type = 3201 AND reward.asset_id = 0 AND
             reward.amount = CASE WHEN reward.stage_id = 110110101 THEN 24 ELSE 10 END) OR
            (reward.source_kind = 'mission' AND reward.source_id = 20011 AND
             reward.assortment_type = 1002 AND reward.asset_id = 0 AND reward.amount = 20) OR
            (reward.source_kind = 'mission' AND reward.source_id = 20012 AND
             reward.assortment_type = 1101 AND reward.asset_id = 0 AND reward.amount = 5000) OR
            (reward.source_kind = 'mission' AND reward.source_id = 20013 AND
             reward.assortment_type = 2201 AND reward.asset_id = 30000006 AND
             reward.amount = 5) OR
            (reward.source_kind = 'mission_all' AND reward.source_id = reward.stage_id AND
             reward.assortment_type = 1002 AND reward.asset_id = 0 AND reward.amount = 30)
        )
    ON CONFLICT (user_id, source_key) DO NOTHING
    RETURNING user_id, assortment_type, asset_id, delta, created_at
), aggregated_asset_ledger AS (
    SELECT
        user_id,
        assortment_type,
        asset_id,
        SUM(delta) AS delta,
        MAX(created_at) AS updated_at
    FROM inserted_asset_ledger
    GROUP BY user_id, assortment_type, asset_id
)
INSERT INTO player_asset_balances
    (user_id, assortment_type, asset_id, amount, updated_at)
SELECT user_id, assortment_type, asset_id, delta, updated_at
FROM aggregated_asset_ledger
ON CONFLICT (user_id, assortment_type, asset_id) DO UPDATE SET
    amount = player_asset_balances.amount + EXCLUDED.amount,
    updated_at = GREATEST(player_asset_balances.updated_at, EXCLUDED.updated_at);
