SET LOCAL lock_timeout = '5s';

CREATE TABLE player_mercenary_supports (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mercenary_id INTEGER NOT NULL CHECK (mercenary_id BETWEEN 1 AND 3),
    auth_id INTEGER GENERATED ALWAYS AS IDENTITY UNIQUE,
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    revision TEXT NOT NULL CHECK (revision = 'mercenary-support-selection-local/v1'),
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, mercenary_id),
    UNIQUE (user_id, unit_id),
    FOREIGN KEY (user_id, unit_id) REFERENCES player_units(user_id, unit_id) ON DELETE CASCADE
);

CREATE TABLE player_mercenary_support_equipments (
    user_id BIGINT NOT NULL,
    mercenary_id INTEGER NOT NULL,
    slot INTEGER NOT NULL CHECK (slot BETWEEN 1 AND 2),
    equipment_auth_id INTEGER NOT NULL,
    PRIMARY KEY (user_id, mercenary_id, slot),
    UNIQUE (user_id, equipment_auth_id),
    FOREIGN KEY (user_id, mercenary_id)
        REFERENCES player_mercenary_supports(user_id, mercenary_id) ON DELETE CASCADE,
    FOREIGN KEY (user_id, equipment_auth_id)
        REFERENCES player_equipments(user_id, auth_id)
);
