CREATE TABLE IF NOT EXISTS players (
    user_id BIGSERIAL PRIMARY KEY,
    device_uuid TEXT NOT NULL UNIQUE,
    alias_id TEXT NOT NULL UNIQUE,
    user_name TEXT NOT NULL,
    user_comment TEXT NOT NULL DEFAULT '',
    profile_setting JSONB NULL,
    crypto_key TEXT NOT NULL,
    access_token TEXT NOT NULL,
    session_id TEXT NOT NULL DEFAULT '',
    is_created BOOLEAN NOT NULL DEFAULT FALSE,
    total_login_count INTEGER NOT NULL DEFAULT 0,
    last_login_at TIMESTAMPTZ NULL,
    introduction_checkpoint INTEGER NOT NULL DEFAULT 0,
    tutorial_gacha_played BOOLEAN NOT NULL DEFAULT FALSE,
    checked_function_ids INTEGER[] NOT NULL DEFAULT ARRAY[]::INTEGER[],
    favorite_unit_id INTEGER NOT NULL DEFAULT 201,
    is_favorite_unit_promotion BOOLEAN NOT NULL DEFAULT FALSE,
    home_background_id INTEGER NOT NULL DEFAULT 16000001,
    home_bgm_id INTEGER NOT NULL DEFAULT 17000003,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_players_access_token
    ON players (user_id, access_token);

DO $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM information_schema.columns
        WHERE table_schema = current_schema()
          AND table_name = 'players'
          AND column_name = 'user_id'
          AND data_type <> 'bigint'
    ) THEN
        ALTER TABLE players
            ALTER COLUMN user_id TYPE BIGINT;
    END IF;
END
$$;

ALTER TABLE players
    ADD COLUMN IF NOT EXISTS introduction_checkpoint INTEGER NOT NULL DEFAULT 0;
ALTER TABLE players
    ALTER COLUMN introduction_checkpoint SET DEFAULT 0;
ALTER TABLE players
    ADD COLUMN IF NOT EXISTS tutorial_gacha_played BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE players
    ADD COLUMN IF NOT EXISTS checked_function_ids INTEGER[] NOT NULL DEFAULT ARRAY[]::INTEGER[];
ALTER TABLE players
    ADD COLUMN IF NOT EXISTS user_comment TEXT NOT NULL DEFAULT '';
ALTER TABLE players
    ADD COLUMN IF NOT EXISTS profile_setting JSONB NULL;
ALTER TABLE players
    ADD COLUMN IF NOT EXISTS favorite_unit_id INTEGER NOT NULL DEFAULT 201;
ALTER TABLE players
    ALTER COLUMN favorite_unit_id SET DEFAULT 201;
ALTER TABLE players
    ADD COLUMN IF NOT EXISTS is_favorite_unit_promotion BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE players
    ADD COLUMN IF NOT EXISTS home_background_id INTEGER NOT NULL DEFAULT 16000001;
ALTER TABLE players
    ALTER COLUMN home_background_id SET DEFAULT 16000001;
ALTER TABLE players
    ADD COLUMN IF NOT EXISTS home_bgm_id INTEGER NOT NULL DEFAULT 17000003;
ALTER TABLE players
    ALTER COLUMN home_bgm_id SET DEFAULT 17000003;
ALTER SEQUENCE IF EXISTS players_user_id_seq AS BIGINT;

CREATE TABLE IF NOT EXISTS player_home_background_entitlements (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    item_id INTEGER NOT NULL CHECK (item_id > 0),
    PRIMARY KEY (user_id, item_id)
);

CREATE TABLE IF NOT EXISTS player_home_background_entitlement_seed_state (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE
);

INSERT INTO player_home_background_entitlement_seed_state (user_id)
SELECT user_id
FROM players
ON CONFLICT (user_id) DO NOTHING;

CREATE TABLE IF NOT EXISTS player_home_bgm_entitlements (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    item_id INTEGER NOT NULL CHECK (item_id > 0),
    PRIMARY KEY (user_id, item_id)
);

CREATE TABLE IF NOT EXISTS player_home_bgm_entitlement_seed_state (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE
);

INSERT INTO player_home_bgm_entitlement_seed_state (user_id)
SELECT user_id
FROM players
ON CONFLICT (user_id) DO NOTHING;

CREATE TABLE IF NOT EXISTS player_units (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    unit_id INTEGER NOT NULL,
    got_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    level INTEGER NOT NULL DEFAULT 1,
    exp INTEGER NOT NULL DEFAULT 0,
    promotion_level INTEGER NOT NULL DEFAULT 0,
    unit_rank INTEGER NOT NULL DEFAULT 1,
    skill_max_step INTEGER NOT NULL DEFAULT 0,
    is_view_promotion BOOLEAN NOT NULL DEFAULT FALSE,
    synonym_max_hp INTEGER NOT NULL DEFAULT 0,
    synonym_attack INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (user_id, unit_id)
);

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS got_at TIMESTAMPTZ NULL;
UPDATE player_units AS unit
SET got_at = player.created_at
FROM players AS player
WHERE unit.user_id = player.user_id
  AND unit.got_at IS NULL;
ALTER TABLE player_units
    ALTER COLUMN got_at SET DEFAULT NOW();
ALTER TABLE player_units
    ALTER COLUMN got_at SET NOT NULL;

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS level INTEGER;
UPDATE player_units SET level = 1 WHERE level IS NULL;
ALTER TABLE player_units ALTER COLUMN level SET DEFAULT 1;
ALTER TABLE player_units ALTER COLUMN level SET NOT NULL;

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS exp INTEGER;
UPDATE player_units SET exp = 0 WHERE exp IS NULL;
ALTER TABLE player_units ALTER COLUMN exp SET DEFAULT 0;
ALTER TABLE player_units ALTER COLUMN exp SET NOT NULL;

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS promotion_level INTEGER;
UPDATE player_units SET promotion_level = 0 WHERE promotion_level IS NULL;
ALTER TABLE player_units ALTER COLUMN promotion_level SET DEFAULT 0;
ALTER TABLE player_units ALTER COLUMN promotion_level SET NOT NULL;

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS unit_rank INTEGER;
UPDATE player_units SET unit_rank = 1 WHERE unit_rank IS NULL;
ALTER TABLE player_units ALTER COLUMN unit_rank SET DEFAULT 1;
ALTER TABLE player_units ALTER COLUMN unit_rank SET NOT NULL;

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS skill_max_step INTEGER;
UPDATE player_units
SET skill_max_step = CASE WHEN unit_id IN (101, 201) THEN 3 ELSE 0 END
WHERE skill_max_step IS NULL;
ALTER TABLE player_units ALTER COLUMN skill_max_step SET DEFAULT 0;
ALTER TABLE player_units ALTER COLUMN skill_max_step SET NOT NULL;

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS is_view_promotion BOOLEAN;
UPDATE player_units SET is_view_promotion = FALSE WHERE is_view_promotion IS NULL;
ALTER TABLE player_units ALTER COLUMN is_view_promotion SET DEFAULT FALSE;
ALTER TABLE player_units ALTER COLUMN is_view_promotion SET NOT NULL;

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS synonym_max_hp INTEGER;
UPDATE player_units SET synonym_max_hp = 0 WHERE synonym_max_hp IS NULL;
ALTER TABLE player_units ALTER COLUMN synonym_max_hp SET DEFAULT 0;
ALTER TABLE player_units ALTER COLUMN synonym_max_hp SET NOT NULL;

ALTER TABLE player_units
    ADD COLUMN IF NOT EXISTS synonym_attack INTEGER;
UPDATE player_units SET synonym_attack = 0 WHERE synonym_attack IS NULL;
ALTER TABLE player_units ALTER COLUMN synonym_attack SET DEFAULT 0;
ALTER TABLE player_units ALTER COLUMN synonym_attack SET NOT NULL;

INSERT INTO player_units (
    user_id,
    unit_id,
    got_at,
    level,
    exp,
    promotion_level,
    unit_rank,
    skill_max_step,
    is_view_promotion,
    synonym_max_hp,
    synonym_attack
)
SELECT
    user_id,
    starter.unit_id,
    created_at,
    1,
    0,
    0,
    1,
    3,
    FALSE,
    0,
    0
FROM players
CROSS JOIN unnest(ARRAY[101, 201]) AS starter (unit_id)
ON CONFLICT (user_id, unit_id) DO NOTHING;

UPDATE players AS player
SET favorite_unit_id = 201,
    is_favorite_unit_promotion = FALSE
WHERE player.favorite_unit_id <= 0;

ALTER TABLE players
    DROP CONSTRAINT IF EXISTS fk_players_favorite_unit;

CREATE TABLE IF NOT EXISTS player_decks (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    deck_id INTEGER NOT NULL CHECK (deck_id BETWEEN 1 AND 7),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, deck_id)
);

ALTER TABLE player_decks
    ADD COLUMN IF NOT EXISTS created_at TIMESTAMPTZ NULL;
UPDATE player_decks SET created_at = NOW() WHERE created_at IS NULL;
ALTER TABLE player_decks ALTER COLUMN created_at SET DEFAULT NOW();
ALTER TABLE player_decks ALTER COLUMN created_at SET NOT NULL;

ALTER TABLE player_decks
    ADD COLUMN IF NOT EXISTS updated_at TIMESTAMPTZ NULL;
UPDATE player_decks SET updated_at = created_at WHERE updated_at IS NULL;
ALTER TABLE player_decks ALTER COLUMN updated_at SET DEFAULT NOW();
ALTER TABLE player_decks ALTER COLUMN updated_at SET NOT NULL;

CREATE TABLE IF NOT EXISTS player_deck_positions (
    user_id BIGINT NOT NULL,
    deck_id INTEGER NOT NULL,
    pos INTEGER NOT NULL CHECK (pos BETWEEN 1 AND 9),
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    PRIMARY KEY (user_id, deck_id, pos),
    UNIQUE (user_id, deck_id, unit_id),
    FOREIGN KEY (user_id, deck_id)
        REFERENCES player_decks(user_id, deck_id) ON DELETE CASCADE,
    FOREIGN KEY (user_id, unit_id)
        REFERENCES player_units(user_id, unit_id)
        ON DELETE CASCADE
        DEFERRABLE INITIALLY DEFERRED
);

DO $$
BEGIN
    ALTER TABLE player_deck_positions
        DROP CONSTRAINT IF EXISTS player_deck_positions_user_id_unit_id_fkey;
    ALTER TABLE player_deck_positions
        ADD CONSTRAINT player_deck_positions_user_id_unit_id_fkey
        FOREIGN KEY (user_id, unit_id)
        REFERENCES player_units(user_id, unit_id)
        ON DELETE CASCADE
        DEFERRABLE INITIALLY DEFERRED;
EXCEPTION
    WHEN duplicate_object THEN NULL;
END
$$;

WITH seeded_decks AS (
    INSERT INTO player_decks (user_id, deck_id)
    SELECT player.user_id, 1
    FROM players AS player
    WHERE NOT EXISTS (
        SELECT 1
        FROM player_decks AS existing
        WHERE existing.user_id = player.user_id
          AND existing.deck_id = 1
    )
    ON CONFLICT (user_id, deck_id) DO NOTHING
    RETURNING user_id
)
INSERT INTO player_deck_positions (user_id, deck_id, pos, unit_id)
SELECT seeded_decks.user_id,
       1,
       starter.pos,
       starter.unit_id
FROM seeded_decks
CROSS JOIN (
    VALUES
        (1, 101),
        (2, 201)
) AS starter (pos, unit_id)
ON CONFLICT (user_id, deck_id, pos) DO NOTHING;
