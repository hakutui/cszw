SET LOCAL lock_timeout = '5s';

ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_discarded;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_discarded
    CHECK (status <> 40 OR (deck_id = 0 AND deck_json::jsonb = '[]'::jsonb
        AND accept_fingerprint IS NULL AND finish_fingerprint IS NULL
        AND finish_response_json IS NULL AND claimed_at IS NULL AND reduced_time = 0
        AND (NOT is_expired OR (source_ticket_id IS NOT NULL
            AND request_revision = 'expedition-request-local/v2' AND order_available_at <= updated_at))));
