SET LOCAL lock_timeout = '5s';

-- A helper battles on the requester's frozen deck while that requester may
-- challenge another ruin. Keep one direct battle and one rescue per ruin.
DROP INDEX one_active_ruin_battle_per_user;
CREATE UNIQUE INDEX one_active_ruin_battle_per_user
    ON player_ruin_battles(user_id)
    WHERE completed_at IS NULL AND NOT(snapshot ? 'rescue_auth_id');
CREATE UNIQUE INDEX one_active_ruin_rescue_battle_per_ruin
    ON player_ruin_battles(user_id, ruin_id)
    WHERE completed_at IS NULL AND snapshot ? 'rescue_auth_id';
