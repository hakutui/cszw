SET LOCAL lock_timeout = '5s';

ALTER TABLE event_shop_revisions DROP CONSTRAINT ck_event_shop_revisions_config_version;
ALTER TABLE event_shop_revisions ADD CONSTRAINT ck_event_shop_revisions_config_version CHECK (
    config_version IN ('public-beta-v1', 'event1-points-v2') OR
    (event_group_id = 1 AND config_version IN ('launch-event-1-wiki-v1', 'launch-event-1-shared-v2')) OR
    (event_group_id = 2 AND config_version IN ('launch-event-2-wiki-v1', 'launch-event-2-shared-v2')) OR
    (event_group_id = 3 AND config_version IN ('launch-event-3-wiki-v1', 'launch-event-3-shared-v2')) OR
    (event_group_id = 5 AND config_version IN ('launch-event-5-wiki-v1', 'launch-event-5-shared-v2')));
