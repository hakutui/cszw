SET LOCAL lock_timeout = '5s';

-- Synonym slots (異名), Treasure (宝物) and Artifact modules (神器モジュール).
--
-- These three back the compatibility boundaries that used to answer
-- `*_not_captured`: /unit/unlock_synonym_slot, /unit/level_up_synonym_slot,
-- /unit/reroll_synonym_slot, /unit/set_synonyms and /treasure/open.
--
-- Master data (synonyms, series, slot levels, treasures, treasure elements,
-- artifact modules and their level/rarity tables) stays in
-- Content/recovered-synonym-740.json, Content/recovered-treasure-740.json and
-- Content/recovered-artifact-740.json and is intentionally not mirrored here.
--
-- Stores these flows deliberately do NOT get:
--   * the aggregate synonym bonus already lives on player_units as
--     synonym_max_hp / synonym_attack — this migration only adds the per-slot
--     breakdown the client needs for UserUnitSynonymResponseData;
--   * treasure contents are rolled from Master/treasure_elements at open time
--     and land in player_asset_balances, so no per-open ledger is created —
--     player_asset_ledger already records what was granted;
--   * reroll lot tables are not modelled: all four rows of Master/synonym_slots
--     carry reroll_lot_table_id = 0, so the official build never used them and
--     rerolls run off the flat reroll_cost;
--   * request idempotency reuses player_operations, like every other flow.

CREATE TABLE player_unit_synonym_slots (
    user_id BIGINT NOT NULL,
    unit_id INTEGER NOT NULL,
    slot INTEGER NOT NULL CHECK (slot BETWEEN 1 AND 4),
    level INTEGER NOT NULL DEFAULT 1 CHECK (level BETWEEN 1 AND 99),
    synonym_id INTEGER NOT NULL DEFAULT 0 CHECK (synonym_id >= 0),
    max_hp INTEGER NOT NULL DEFAULT 0 CHECK (max_hp >= 0),
    attack INTEGER NOT NULL DEFAULT 0 CHECK (attack >= 0),
    unlocked_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, unit_id, slot),
    FOREIGN KEY (user_id, unit_id) REFERENCES player_units(user_id, unit_id) ON DELETE CASCADE,
    CHECK (updated_at >= unlocked_at)
);

CREATE TABLE player_synonyms (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    synonym_id INTEGER NOT NULL CHECK (synonym_id > 0),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status >= 0),
    got_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, synonym_id),
    CHECK (updated_at >= got_at)
);

CREATE TABLE player_treasures (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    treasure_id INTEGER NOT NULL CHECK (treasure_id > 0),
    item_num BIGINT NOT NULL DEFAULT 0 CHECK (item_num >= 0),
    got_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, treasure_id),
    CHECK (updated_at >= got_at)
);

CREATE TABLE player_artifact_modules (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    artifact_module_id BIGINT NOT NULL CHECK (artifact_module_id > 0),
    stock_num BIGINT NOT NULL DEFAULT 0 CHECK (stock_num >= 0),
    current_level INTEGER NOT NULL DEFAULT 0 CHECK (current_level BETWEEN 0 AND 50),
    got_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, artifact_module_id),
    CHECK (updated_at >= got_at)
);

CREATE INDEX player_artifact_modules_activated
    ON player_artifact_modules(user_id)
    WHERE current_level > 0;
