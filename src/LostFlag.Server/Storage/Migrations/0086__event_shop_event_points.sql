SET LOCAL lock_timeout = '5s';

ALTER TABLE event_shop_revisions
    DROP CONSTRAINT IF EXISTS event_shop_revisions_config_version_check;

ALTER TABLE event_shop_revisions
    ADD CONSTRAINT ck_event_shop_revisions_config_version
        CHECK (config_version IN ('public-beta-v1', 'event1-points-v2'));
