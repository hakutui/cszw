SET LOCAL lock_timeout = '5s';

-- No FK to the mutable support selection: changing/clearing a slot must retain earned rewards.
CREATE TABLE mercenary_battle_uses (
    ticket_id UUID PRIMARY KEY REFERENCES battle_tickets(ticket_id) ON DELETE CASCADE,
    borrower_user_id BIGINT NOT NULL REFERENCES players(user_id),
    owner_user_id BIGINT NOT NULL REFERENCES players(user_id),
    mercenary_id INTEGER NOT NULL CHECK (mercenary_id BETWEEN 1 AND 3),
    auth_id INTEGER NOT NULL CHECK (auth_id > 0),
    rule_revision TEXT NOT NULL CHECK (length(rule_revision) > 0),
    mode TEXT NOT NULL CHECK (mode = 'normal'),
    business_date DATE NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    reward_ordinary_coin INTEGER NOT NULL CHECK (reward_ordinary_coin > 0),
    settled_at TIMESTAMPTZ NULL,
    claimed_at TIMESTAMPTZ NULL,
    claim_operation_key TEXT NULL,
    CHECK (borrower_user_id <> owner_user_id),
    CHECK ((claimed_at IS NULL AND claim_operation_key IS NULL) OR
           (claimed_at IS NOT NULL AND claim_operation_key IS NOT NULL AND settled_at IS NOT NULL))
);
CREATE INDEX ix_mercenary_battle_uses_borrower
    ON mercenary_battle_uses (borrower_user_id, owner_user_id, mercenary_id, auth_id);
CREATE INDEX ix_mercenary_battle_uses_pending_owner
    ON mercenary_battle_uses (owner_user_id, settled_at, ticket_id)
    WHERE settled_at IS NOT NULL AND claimed_at IS NULL;
