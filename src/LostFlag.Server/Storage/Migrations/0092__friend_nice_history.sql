SET LOCAL lock_timeout = '5s';

CREATE TABLE friend_nice_history (
    sender_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    receiver_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    business_date DATE NOT NULL,
    received_at TIMESTAMPTZ NOT NULL,
    revision TEXT NOT NULL CHECK (revision = 'friend-nice-local/v1'),
    PRIMARY KEY (sender_user_id, receiver_user_id, business_date),
    CHECK (sender_user_id > 0 AND receiver_user_id > 0 AND sender_user_id <> receiver_user_id)
);

CREATE INDEX ix_friend_nice_received
    ON friend_nice_history (receiver_user_id, received_at DESC, sender_user_id);
CREATE INDEX ix_friend_nice_sent_day
    ON friend_nice_history (sender_user_id, business_date, receiver_user_id);
