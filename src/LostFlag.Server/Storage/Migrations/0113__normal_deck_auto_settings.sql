SET LOCAL lock_timeout = '5s';

-- Normal decks never persisted the automatic battle settings the client sends
-- with /user/deck_save, so every save round-tripped back as null and the deck
-- editor lost the player's choices. Expedition decks already store their whole
-- payload as JSONB; normal decks only need the auto settings object.
ALTER TABLE player_decks
    ADD COLUMN IF NOT EXISTS auto_settings_json JSONB;

ALTER TABLE player_decks
    ADD CONSTRAINT player_decks_auto_settings_json_is_object
    CHECK (auto_settings_json IS NULL OR jsonb_typeof(auto_settings_json) = 'object');
