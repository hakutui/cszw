SET LOCAL lock_timeout = '5s';

-- Immutable native support selections; no FK to the owner's mutable slot.
CREATE TABLE mercenary_gameplay_uses (
    use_id UUID PRIMARY KEY,
    mode TEXT NOT NULL CHECK (mode IN ('raid','totalwar','ruin')),
    battle_id UUID NOT NULL,
    borrower_user_id BIGINT NOT NULL REFERENCES players(user_id),
    owner_user_id BIGINT NOT NULL REFERENCES players(user_id),
    mercenary_id INTEGER NOT NULL CHECK (mercenary_id BETWEEN 1 AND 3),
    auth_id INTEGER NOT NULL CHECK (auth_id > 0),
    business_date DATE NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    mercenary_json JSONB NOT NULL CHECK (jsonb_typeof(mercenary_json) = 'object'),
    rule_revision TEXT NOT NULL,
    reward_ordinary_coin INTEGER NOT NULL CHECK (reward_ordinary_coin > 0),
    settled_at TIMESTAMPTZ,
    claimed_at TIMESTAMPTZ,
    claim_operation_key TEXT,
    CHECK (borrower_user_id <> owner_user_id),
    CHECK ((claimed_at IS NULL AND claim_operation_key IS NULL) OR
        (claimed_at IS NOT NULL AND claim_operation_key IS NOT NULL AND settled_at IS NOT NULL)),
    UNIQUE (mode,battle_id,owner_user_id,mercenary_id)
);
CREATE UNIQUE INDEX ux_mercenary_gameplay_daily ON mercenary_gameplay_uses
    (mode,borrower_user_id,owner_user_id,mercenary_id,business_date) WHERE mode IN ('raid','ruin');
CREATE INDEX ix_mercenary_gameplay_pending ON mercenary_gameplay_uses(owner_user_id,settled_at,use_id)
    WHERE settled_at IS NOT NULL AND claimed_at IS NULL;
CREATE INDEX ix_mercenary_gameplay_borrower ON mercenary_gameplay_uses(borrower_user_id,mode,started_at);
