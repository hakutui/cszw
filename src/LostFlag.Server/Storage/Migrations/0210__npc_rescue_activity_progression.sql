SET LOCAL lock_timeout = '5s';

-- Continue recording victories after the daily reward quota is exhausted.
ALTER TABLE npc_rescue_successes DROP CONSTRAINT npc_rescue_successes_ordinal_check,
    ADD CONSTRAINT npc_rescue_successes_ordinal_check CHECK (ordinal > 0),
    DROP CONSTRAINT npc_rescue_successes_reward_point_check,
    ADD CONSTRAINT npc_rescue_successes_reward_point_check CHECK (reward_point BETWEEN 0 AND 100000);

-- A publication can switch between hourly refreshes. Preserve the existing
-- commission and success identities, including all accepted snapshots.
ALTER TABLE npc_rescue_batches ADD COLUMN batch_id BIGINT GENERATED ALWAYS AS IDENTITY,
    ADD COLUMN publication_key TEXT,
    ADD COLUMN retired_at TIMESTAMPTZ;
ALTER TABLE npc_rescue_commissions ADD COLUMN batch_id BIGINT;
UPDATE npc_rescue_commissions n SET batch_id=b.batch_id
FROM npc_rescue_batches b WHERE b.starts_at=n.batch_starts_at;
ALTER TABLE npc_rescue_commissions DROP COLUMN batch_starts_at,
    ALTER COLUMN batch_id SET NOT NULL;
ALTER TABLE npc_rescue_batches DROP CONSTRAINT npc_rescue_batches_pkey,
    ADD PRIMARY KEY (batch_id);
ALTER TABLE npc_rescue_commissions ADD FOREIGN KEY (batch_id) REFERENCES npc_rescue_batches(batch_id),
    ADD UNIQUE (batch_id, ordinal);
CREATE INDEX npc_rescue_batch_started ON npc_rescue_batches(starts_at DESC);
CREATE INDEX npc_rescue_batch_publication ON npc_rescue_batches(publication_key) WHERE retired_at IS NULL;
