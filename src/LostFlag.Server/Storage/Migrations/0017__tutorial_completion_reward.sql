ALTER TABLE players
    ADD COLUMN tutorial_completion_reward_eligible BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE players
    ADD COLUMN tutorial_completion_reward_revision TEXT NULL;
ALTER TABLE players
    ADD COLUMN tutorial_completion_reward_granted_at TIMESTAMPTZ NULL;

ALTER TABLE players
    ALTER COLUMN tutorial_completion_reward_eligible SET DEFAULT TRUE;

ALTER TABLE players
    ADD CONSTRAINT players_tutorial_completion_reward_grant_shape_check
    CHECK (
        (tutorial_completion_reward_revision IS NULL AND
         tutorial_completion_reward_granted_at IS NULL) OR
        (length(btrim(tutorial_completion_reward_revision)) BETWEEN 1 AND 160 AND
         tutorial_completion_reward_granted_at IS NOT NULL)
    );

ALTER TABLE players
    ADD CONSTRAINT players_tutorial_completion_reward_eligibility_check
    CHECK (
        tutorial_completion_reward_eligible OR
        (tutorial_completion_reward_revision IS NULL AND
         tutorial_completion_reward_granted_at IS NULL)
    );

ALTER TABLE players
    ADD CONSTRAINT players_tutorial_completion_reward_requires_completed_tutorial_check
    CHECK (
        tutorial_completion_reward_revision IS NULL OR
        (tutorial_gacha_played AND introduction_checkpoint >= 21)
    );
