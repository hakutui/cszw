SET LOCAL lock_timeout = '5s';

-- A Master day can contain more than one present-box item.  Keep the
-- original user/bonus/day identity and add only the item ordinal, so existing
-- receipts remain idempotent while preserving every reward row.
ALTER TABLE launch_event_login_deliveries
    ADD COLUMN reward_index INTEGER NOT NULL DEFAULT 0 CHECK (reward_index >= 0);

ALTER TABLE launch_event_login_deliveries
    DROP CONSTRAINT launch_event_login_deliveries_pkey;

ALTER TABLE launch_event_login_deliveries
    ADD CONSTRAINT launch_event_login_deliveries_pkey
    PRIMARY KEY (user_id, login_bonus_id, business_date, reward_index);

ALTER TABLE launch_event_login_deliveries
    DROP CONSTRAINT launch_event_login_deliveries_catalog_revision_check;

ALTER TABLE launch_event_login_deliveries
    ADD CONSTRAINT launch_event_login_deliveries_catalog_revision_check
    CHECK (catalog_revision = 'lostflag-launch-event-login-bonuses/v1');

CREATE TABLE IF NOT EXISTS catalog_login_bonuses (
    login_bonus_id INTEGER PRIMARY KEY CHECK (login_bonus_id > 0)
);
ALTER TABLE launch_event_login_deliveries DROP CONSTRAINT launch_event_login_deliveries_login_bonus_id_check;
ALTER TABLE launch_event_login_deliveries ADD CONSTRAINT launch_event_login_deliveries_login_bonus_id_check
    FOREIGN KEY (login_bonus_id) REFERENCES catalog_login_bonuses(login_bonus_id);

ALTER TABLE launch_event_login_deliveries
    DROP CONSTRAINT launch_event_login_deliveries_step_check;
ALTER TABLE launch_event_login_deliveries
    ADD CONSTRAINT launch_event_login_deliveries_step_check CHECK (step BETWEEN 1 AND 28);

-- Original follow-up login days include two typed treasure rewards and the
-- closing ordinary mirrors. Admit only their exact Master IDs.
ALTER TABLE player_present_inbox
    DROP CONSTRAINT ck_player_present_inbox_supported_asset,
    ADD CONSTRAINT ck_player_present_inbox_supported_asset CHECK (
        (assortment_type IN (1002, 1101, 3201, 5000, 6000) AND asset_id = 0) OR
        (assortment_type = 2201 AND asset_id > 0) OR
        (assortment_type = 2501 AND
         asset_id IN (12001, 22001, 32001, 13001, 23001, 33001, 31383, 31384)) OR
        (assortment_type = 10201 AND asset_id IN (100003, 100006)));
