SET LOCAL lock_timeout = '5s';

CREATE TABLE player_specialized_decks (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mode INTEGER NOT NULL CHECK (mode IN (1, 2)),
    deck_group_id INTEGER NOT NULL,
    deck_id INTEGER NOT NULL CHECK (deck_id BETWEEN 1 AND 5),
    deck_json JSONB NOT NULL CHECK (jsonb_typeof(deck_json) = 'object'),
    revision TEXT NOT NULL CHECK (revision = 'specialized-decks-local/v1'),
    PRIMARY KEY (user_id, mode, deck_group_id, deck_id),
    CHECK ((mode = 1 AND deck_group_id = 1) OR (mode = 2 AND deck_group_id = 0)),
    CHECK ((deck_json->>'DeckId')::INTEGER = deck_id)
);

CREATE TABLE player_specialized_deck_equipments (
    user_id BIGINT NOT NULL,
    mode INTEGER NOT NULL,
    deck_group_id INTEGER NOT NULL,
    deck_id INTEGER NOT NULL,
    equipment_auth_id INTEGER NOT NULL,
    PRIMARY KEY (user_id, mode, deck_group_id, deck_id, equipment_auth_id),
    FOREIGN KEY (user_id, mode, deck_group_id, deck_id)
        REFERENCES player_specialized_decks(user_id, mode, deck_group_id, deck_id) ON DELETE CASCADE,
    FOREIGN KEY (user_id, equipment_auth_id) REFERENCES player_equipments(user_id, auth_id)
);

CREATE TABLE player_specialized_deck_operations (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mode INTEGER NOT NULL CHECK (mode IN (1, 2)),
    operation_id TEXT NOT NULL CHECK (length(operation_id) BETWEEN 1 AND 128),
    request_json JSONB NOT NULL CHECK (jsonb_typeof(request_json) = 'object'),
    response_json JSONB NOT NULL CHECK (jsonb_typeof(response_json) = 'object'),
    PRIMARY KEY (user_id, mode, operation_id)
);
