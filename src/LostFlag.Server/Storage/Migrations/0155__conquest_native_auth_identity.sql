SET LOCAL lock_timeout = '5s';

-- The native conquest callbacks address a request with an integer auth_id.
-- Keep the internal UUID as the durable primary key, but give every order a
-- stable native identity so lock/cancel/finish can survive a restart and a
-- fresh session without inventing a UUID-shaped client contract.
CREATE SEQUENCE IF NOT EXISTS player_conquest_auth_id_seq AS BIGINT;
ALTER SEQUENCE player_conquest_auth_id_seq MAXVALUE 2147483647;
SELECT setval('player_conquest_auth_id_seq', 1600000000, FALSE);

ALTER TABLE player_conquest_orders
    ADD COLUMN IF NOT EXISTS native_auth_id BIGINT NULL;

UPDATE player_conquest_orders
SET native_auth_id = nextval('player_conquest_auth_id_seq')
WHERE native_auth_id IS NULL;

ALTER TABLE player_conquest_orders
    ALTER COLUMN native_auth_id SET DEFAULT nextval('player_conquest_auth_id_seq'),
    ALTER COLUMN native_auth_id SET NOT NULL;

ALTER SEQUENCE player_conquest_auth_id_seq
    OWNED BY player_conquest_orders.native_auth_id;

ALTER TABLE player_conquest_orders
    ADD CONSTRAINT ck_player_conquest_orders_native_auth_id
        CHECK (native_auth_id BETWEEN 1 AND 2147483647);

CREATE UNIQUE INDEX IF NOT EXISTS player_conquest_orders_native_auth_id
    ON player_conquest_orders(native_auth_id);
