SET LOCAL lock_timeout = '5s';

ALTER TABLE player_expeditions
    ADD COLUMN IF NOT EXISTS request_revision TEXT NULL,
    ADD COLUMN IF NOT EXISTS duration_seconds INTEGER NULL,
    ADD COLUMN IF NOT EXISTS source_ticket_id UUID NULL,
    ADD COLUMN IF NOT EXISTS source_drop_ordinal INTEGER NULL,
    ADD COLUMN IF NOT EXISTS drawing_item_id BIGINT NULL;

UPDATE player_expeditions
SET request_revision = COALESCE(request_revision, 'expedition-permanent/v1'),
    duration_seconds = COALESCE(duration_seconds, 10800);

ALTER TABLE player_expeditions
    ALTER COLUMN request_revision SET NOT NULL,
    ALTER COLUMN duration_seconds SET NOT NULL,
    ALTER COLUMN accept_fingerprint DROP NOT NULL;

ALTER TABLE player_expeditions
    DROP CONSTRAINT IF EXISTS player_expeditions_pkey,
    DROP CONSTRAINT IF EXISTS player_expeditions_status_check,
    DROP CONSTRAINT IF EXISTS player_expeditions_position_check,
    DROP CONSTRAINT IF EXISTS player_expeditions_event_id_check,
    DROP CONSTRAINT IF EXISTS player_expeditions_request_id_check;

-- Legacy permanent requests used user_id as auth_id. Keep the historical value
-- when Unity can represent it and remap only oversized rows to the per-user-safe ID.
UPDATE player_expeditions
SET auth_id = 1
WHERE auth_id NOT BETWEEN 1 AND 2147483647;

CREATE SEQUENCE IF NOT EXISTS player_expedition_auth_id_seq AS BIGINT;

ALTER SEQUENCE player_expedition_auth_id_seq
    MAXVALUE 2147483647;

SELECT setval('player_expedition_auth_id_seq', 1000000000, FALSE);

ALTER TABLE player_expeditions
    ALTER COLUMN auth_id SET DEFAULT nextval('player_expedition_auth_id_seq');

ALTER SEQUENCE player_expedition_auth_id_seq
    OWNED BY player_expeditions.auth_id;

ALTER TABLE player_expeditions
    ADD CONSTRAINT player_expeditions_pkey PRIMARY KEY (user_id, auth_id),
    ADD CONSTRAINT ck_player_expeditions_auth_id_int32
        CHECK (auth_id BETWEEN 1 AND 2147483647),
    ADD CONSTRAINT ck_player_expeditions_status
        CHECK (status IN (20, 30, 50, 60)),
    ADD CONSTRAINT ck_player_expeditions_position
        CHECK (position > 0),
    ADD CONSTRAINT ck_player_expeditions_event_id
        CHECK (event_id >= 0),
    ADD CONSTRAINT ck_player_expeditions_request_id
        CHECK (request_id > 0),
    ADD CONSTRAINT ck_player_expeditions_request_revision
        CHECK (length(btrim(request_revision)) BETWEEN 1 AND 160),
    ADD CONSTRAINT ck_player_expeditions_duration
        CHECK (duration_seconds > 0),
    ADD CONSTRAINT ck_player_expeditions_before_state
        CHECK (
            status <> 20 OR
            (deck_id = 0 AND accept_fingerprint IS NULL AND
             finish_fingerprint IS NULL AND finish_response_json IS NULL)),
    ADD CONSTRAINT ck_player_expeditions_drop_source
        CHECK (
            (
                source_ticket_id IS NULL AND
                source_drop_ordinal IS NULL AND
                drawing_item_id IS NULL
            ) OR
            (
                source_ticket_id IS NOT NULL AND
                source_drop_ordinal > 0 AND
                drawing_item_id IN (13000001, 13000002, 13000003)
            ));

ALTER TABLE player_expeditions
    ADD CONSTRAINT fk_player_expeditions_source_ticket
        FOREIGN KEY (source_ticket_id)
        REFERENCES battle_tickets(ticket_id)
        ON DELETE RESTRICT;

CREATE UNIQUE INDEX IF NOT EXISTS ux_player_expeditions_drop_source
    ON player_expeditions (source_ticket_id, source_drop_ordinal)
    WHERE source_ticket_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_player_expeditions_user_active
    ON player_expeditions (user_id, status, position, auth_id)
    WHERE status <> 60;
