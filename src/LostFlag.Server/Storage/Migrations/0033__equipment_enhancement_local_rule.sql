SET LOCAL lock_timeout = '5s';

-- The original service transaction is unavailable. This table owns one
-- explicit local compatibility rule: a level-1/0-exp ordinary target consumes
-- one ordinary equipment worth exactly 24 Master EXP and becomes level 2/24.
CREATE TABLE equipment_enhancement_orders (
    enhancement_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NULL CHECK (
        operation_id IS NULL OR
        (char_length(operation_id) BETWEEN 1 AND 128 AND
         operation_id ~ '^[A-Za-z0-9._:-]+$')),
    request_fingerprint TEXT NOT NULL
        CHECK (char_length(request_fingerprint) BETWEEN 1 AND 128),
    rule_revision TEXT NOT NULL CHECK (
        rule_revision = 'lostflag-equipment-enhance-master-57701-levels/v1'),
    base_auth_id INTEGER NOT NULL,
    material_auth_ids_json JSONB NOT NULL CHECK (
        jsonb_typeof(material_auth_ids_json) = 'array' AND
        jsonb_array_length(material_auth_ids_json) = 1),
    before_level INTEGER NOT NULL CHECK (before_level = 1),
    before_exp INTEGER NOT NULL CHECK (before_exp = 0),
    after_level INTEGER NOT NULL CHECK (after_level = 2),
    after_exp INTEGER NOT NULL CHECK (after_exp = 24),
    added_exp INTEGER NOT NULL CHECK (added_exp = 24),
    response_json TEXT NOT NULL
        CHECK (char_length(response_json) BETWEEN 1 AND 262144),
    requested_at TIMESTAMPTZ NOT NULL,
    replay_until TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ NOT NULL,
    UNIQUE (enhancement_id, user_id),
    FOREIGN KEY (user_id, base_auth_id)
        REFERENCES player_equipments(user_id, auth_id) ON DELETE RESTRICT,
    CHECK (replay_until = requested_at + INTERVAL '15 seconds'),
    CHECK (completed_at >= requested_at)
);

CREATE UNIQUE INDEX ux_equipment_enhancement_orders_user_operation
    ON equipment_enhancement_orders (user_id, operation_id)
    WHERE operation_id IS NOT NULL;

CREATE INDEX ix_equipment_enhancement_orders_transport_replay
    ON equipment_enhancement_orders
        (user_id, request_fingerprint, replay_until DESC)
    WHERE operation_id IS NULL;

ALTER TABLE player_equipments
    ADD COLUMN consumed_at TIMESTAMPTZ NULL,
    ADD COLUMN consumed_by_enhancement_id UUID NULL;

ALTER TABLE player_equipments
    ADD CONSTRAINT ck_player_equipments_consumption_pair CHECK (
        (consumed_at IS NULL AND consumed_by_enhancement_id IS NULL) OR
        (consumed_at IS NOT NULL AND consumed_by_enhancement_id IS NOT NULL)),
    ADD CONSTRAINT ck_player_equipments_consumption_time CHECK (
        consumed_at IS NULL OR consumed_at >= got_at),
    ADD CONSTRAINT ck_player_equipments_single_disposition CHECK (
        NOT (sold_at IS NOT NULL AND consumed_at IS NOT NULL)),
    ADD CONSTRAINT ck_player_equipments_consumed_not_warehouse CHECK (
        consumed_at IS NULL OR warehouse_id IS NULL),
    ADD CONSTRAINT fk_player_equipments_enhancement_consumption
        FOREIGN KEY (consumed_by_enhancement_id, user_id)
        REFERENCES equipment_enhancement_orders(enhancement_id, user_id)
        ON DELETE RESTRICT;

DROP INDEX ix_player_equipments_active_user_auth;
CREATE INDEX ix_player_equipments_active_user_auth
    ON player_equipments (user_id, auth_id)
    WHERE sold_at IS NULL AND consumed_at IS NULL;

DROP INDEX ix_player_equipments_warehouse;
CREATE INDEX ix_player_equipments_warehouse
    ON player_equipments (user_id, warehouse_id, auth_id)
    WHERE sold_at IS NULL AND consumed_at IS NULL;
