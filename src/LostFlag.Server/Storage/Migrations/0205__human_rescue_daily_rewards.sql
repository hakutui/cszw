SET LOCAL lock_timeout = '5s';

CREATE TABLE human_rescue_successes (
    request_auth_id BIGINT PRIMARY KEY REFERENCES player_rescue_requests(auth_id),
    user_id BIGINT NOT NULL REFERENCES players(user_id),
    business_date DATE NOT NULL,
    ordinal INTEGER NOT NULL CHECK (ordinal > 0),
    reward_point BIGINT NOT NULL CHECK (reward_point IN (0,100)),
    completed_at TIMESTAMPTZ NOT NULL,
    UNIQUE(user_id,business_date,ordinal)
);

-- Preserve old victories and unclaimed reports without touching past currency.
-- Attribute each victory to its original business day, never its claim day.
INSERT INTO human_rescue_successes(request_auth_id,user_id,business_date,ordinal,reward_point,completed_at)
SELECT auth_id,accepted_user_id,business_date,
    ROW_NUMBER() OVER (PARTITION BY accepted_user_id,business_date ORDER BY completed_at,auth_id)::integer,
    100,completed_at
FROM (
    SELECT auth_id,accepted_user_id,
        ((COALESCE(completed_at,updated_at) AT TIME ZONE 'Asia/Tokyo') - INTERVAL '5 hours')::date AS business_date,
        COALESCE(completed_at,updated_at) AS completed_at
    FROM player_rescue_requests
    WHERE requester_user_id IS NOT NULL AND accepted_user_id IS NOT NULL AND status=3
) AS previous_successes;
