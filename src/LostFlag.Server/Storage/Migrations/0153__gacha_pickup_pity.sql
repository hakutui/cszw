-- New-version draws only. Do not derive counters from historical orders.
CREATE TABLE player_gacha_pickup_pity (
    user_id bigint NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    pool_id integer NOT NULL CHECK (pool_id > 0),
    mirror_misses integer NOT NULL CHECK (mirror_misses BETWEEN 0 AND 149),
    character_misses integer NOT NULL CHECK (character_misses BETWEEN 0 AND 299),
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (user_id, pool_id),
    CHECK (mirror_misses <> 149 OR character_misses <> 299)
);
