SET LOCAL lock_timeout = '5s';

ALTER TABLE player_rescue_requests ADD COLUMN requester_deployment_id UUID NULL
    REFERENCES event_release_deployments(deployment_id);

-- Bind only a publication actually effective when the request was posted.
-- Ambiguous or missing history remains unbound; never choose a later period.
WITH candidates AS (
    SELECT request.auth_id, deployment.deployment_id,
        COUNT(*) OVER (PARTITION BY request.auth_id) AS matches
    FROM player_rescue_requests request
    JOIN event_release_revisions revision ON request.target_battle_id=ANY(revision.published_stage_ids)
        AND request.target_event_id IN (0,revision.root_event_id)
    JOIN event_release_deployments deployment ON deployment.revision_id=revision.revision_id
        AND deployment.starts_at<=request.created_at
        AND request.created_at<COALESCE(deployment.retired_at,deployment.ends_at)
        AND deployment.published_at<=request.created_at
    WHERE request.requester_user_id IS NOT NULL AND request.target_battle_category=1
)
UPDATE player_rescue_requests request SET requester_deployment_id=candidate.deployment_id
FROM candidates candidate WHERE candidate.auth_id=request.auth_id AND candidate.matches=1;

CREATE TABLE requester_rescue_entitlements (
    request_auth_id BIGINT NOT NULL UNIQUE REFERENCES player_rescue_requests(auth_id),
    requester_user_id BIGINT NOT NULL REFERENCES players(user_id),
    deployment_id UUID NOT NULL REFERENCES event_release_deployments(deployment_id),
    target_battle_category INTEGER NOT NULL CHECK (target_battle_category=1),
    target_battle_id INTEGER NOT NULL,
    target_battle_level INTEGER NOT NULL CHECK (target_battle_level=0),
    completed_at TIMESTAMPTZ NOT NULL,
    presentbox_slot_id INTEGER NULL,
    PRIMARY KEY(requester_user_id,deployment_id,target_battle_category,target_battle_id,target_battle_level)
);

-- Consume existing success rights without creating gifts or changing assets.
INSERT INTO requester_rescue_entitlements(request_auth_id,requester_user_id,deployment_id,
    target_battle_category,target_battle_id,target_battle_level,completed_at)
SELECT DISTINCT ON (requester_user_id,requester_deployment_id,target_battle_id)
    auth_id,requester_user_id,requester_deployment_id,1,target_battle_id,0,COALESCE(completed_at,updated_at)
FROM player_rescue_requests
WHERE requester_user_id IS NOT NULL AND requester_deployment_id IS NOT NULL AND target_battle_category=1 AND status=3
ORDER BY requester_user_id,requester_deployment_id,target_battle_id,COALESCE(completed_at,updated_at),auth_id;

ALTER TABLE player_present_inbox DROP CONSTRAINT ck_player_present_inbox_supported_asset,
    ADD CONSTRAINT ck_player_present_inbox_supported_asset CHECK (
        (assortment_type IN (1002,1040,1101,3201,5000,6000) AND asset_id=0) OR
        (assortment_type=2201 AND asset_id>0) OR
        (assortment_type=2102 AND asset_id BETWEEN 1 AND 2147483647 AND amount=1) OR
        (assortment_type=2501 AND asset_id IN
            (12001,22001,32001,13001,23001,33001,31383,31384,31026,21009,31027)) OR
        (assortment_type=10201 AND asset_id IN (100003,100006)) OR
        (source_kind='equipment_overflow' AND assortment_type=2501 AND asset_id>0 AND amount=1) OR
        (source_kind='expedition_overflow' AND assortment_type=2202 AND asset_id IN
            (13000001,13000002,13000003,13000007,13000008,13000009,13000029) AND amount=1)
    );
