SET LOCAL lock_timeout = '5s';

-- A permanent offer reuses its auth_id but gets a NEW run_id. Keep use history independent
-- of that mutable row and of mutable owner support slots; never create a fake battle ticket.
CREATE TABLE mercenary_expedition_uses (
    run_id UUID PRIMARY KEY,
    borrower_user_id BIGINT NOT NULL REFERENCES players(user_id),
    owner_user_id BIGINT NOT NULL REFERENCES players(user_id),
    mercenary_id INTEGER NOT NULL CHECK (mercenary_id BETWEEN 1 AND 3),
    auth_id INTEGER NOT NULL CHECK (auth_id > 0),
    rule_revision TEXT NOT NULL CHECK (rule_revision = 'mercenary-expedition-local/v1'),
    business_date DATE NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    mercenary_json JSONB NOT NULL CHECK (jsonb_typeof(mercenary_json) = 'object'),
    reward_ordinary_coin INTEGER NOT NULL CHECK (reward_ordinary_coin > 0),
    settled_at TIMESTAMPTZ NULL,
    claimed_at TIMESTAMPTZ NULL,
    claim_operation_key TEXT NULL,
    CHECK (borrower_user_id <> owner_user_id),
    CHECK ((claimed_at IS NULL AND claim_operation_key IS NULL) OR
           (claimed_at IS NOT NULL AND claim_operation_key IS NOT NULL AND settled_at IS NOT NULL)),
    UNIQUE (borrower_user_id, owner_user_id, mercenary_id, business_date)
);
CREATE UNIQUE INDEX ux_mercenary_expedition_active
    ON mercenary_expedition_uses (borrower_user_id, owner_user_id, mercenary_id) WHERE settled_at IS NULL;
CREATE INDEX ix_mercenary_expedition_pending_owner
    ON mercenary_expedition_uses (owner_user_id, settled_at, run_id)
    WHERE settled_at IS NOT NULL AND claimed_at IS NULL;
