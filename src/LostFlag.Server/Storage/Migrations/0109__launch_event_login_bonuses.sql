SET LOCAL lock_timeout = '5s';
CREATE TABLE launch_event_login_deliveries (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    login_bonus_id INTEGER NOT NULL CHECK (login_bonus_id IN (1001,2001,3001,5001,5004)),
    business_date DATE NOT NULL,
    step INTEGER NOT NULL CHECK (step BETWEEN 1 AND 7),
    delivery_count INTEGER NOT NULL CHECK (delivery_count > 0),
    slot_id INTEGER NOT NULL REFERENCES player_present_inbox(slot_id),
    deployment_id UUID NOT NULL REFERENCES event_release_deployments(deployment_id),
    catalog_revision TEXT NOT NULL CHECK (catalog_revision = 'lostflag-launch-event-login-bonuses/v1'),
    delivered_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(user_id,login_bonus_id,business_date),
    UNIQUE(slot_id)
);
