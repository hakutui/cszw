SET LOCAL lock_timeout = '5s';

UPDATE player_asset_transactions
SET request_fingerprint =
    'tutorial_completion_reward:v1:reward:tutorial-completion-6000-free-jewels/v1'
WHERE operation_key = 'tutorial_completion_reward:v1'
  AND source_kind = 'tutorial_completion_reward'
  AND source_id = 40001
  AND request_fingerprint IN (
      'tutorial_completion_reward:v1:reward:lostflag-rewards-p9d-core/v2',
      'tutorial_completion_reward:v1:reward:lostflag-rewards-aggregate/v1',
      'tutorial_completion_reward:v1:reward:lostflag-rewards-aggregate/v2',
      'tutorial_completion_reward:v1:reward:lostflag-rewards-aggregate/v3');
