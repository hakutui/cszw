SET LOCAL lock_timeout = '5s';

CREATE TABLE player_expedition_decks (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    deck_id INTEGER NOT NULL CHECK (deck_id BETWEEN 1 AND 7),
    deck_json JSONB NOT NULL CHECK (jsonb_typeof(deck_json) = 'object'),
    revision TEXT NOT NULL CHECK (revision = 'expedition-decks-local/v1'),
    PRIMARY KEY (user_id, deck_id),
    CHECK ((deck_json->>'DeckId')::INTEGER = deck_id)
);

CREATE TABLE player_expedition_deck_equipments (
    user_id BIGINT NOT NULL,
    deck_id INTEGER NOT NULL,
    equipment_auth_id INTEGER NOT NULL,
    PRIMARY KEY (user_id, deck_id, equipment_auth_id),
    FOREIGN KEY (user_id, deck_id) REFERENCES player_expedition_decks(user_id, deck_id) ON DELETE CASCADE,
    FOREIGN KEY (user_id, equipment_auth_id) REFERENCES player_equipments(user_id, auth_id)
);

CREATE TABLE player_expedition_deck_operations (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NOT NULL CHECK (length(operation_id) BETWEEN 1 AND 128),
    request_json JSONB NOT NULL CHECK (jsonb_typeof(request_json) = 'array'),
    response_json JSONB NOT NULL CHECK (jsonb_typeof(response_json) = 'object'),
    PRIMARY KEY (user_id, operation_id)
);
