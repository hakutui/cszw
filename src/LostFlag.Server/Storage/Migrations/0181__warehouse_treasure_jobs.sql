SET LOCAL lock_timeout = '5s';

CREATE TABLE warehouse_treasure_jobs (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    job_id TEXT NOT NULL CHECK (length(job_id) BETWEEN 1 AND 128),
    quote_id TEXT NOT NULL CHECK (length(quote_id) BETWEEN 1 AND 128),
    snapshot_json TEXT NOT NULL,
    remaining_json TEXT NOT NULL,
    total_count BIGINT NOT NULL CHECK (total_count > 0),
    opened_count BIGINT NOT NULL DEFAULT 0 CHECK (opened_count >= 0 AND opened_count <= total_count),
    next_sequence INTEGER NOT NULL DEFAULT 0 CHECK (next_sequence >= 0),
    state TEXT NOT NULL DEFAULT 'active' CHECK (state IN ('active','completed')),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ,
    PRIMARY KEY (user_id,job_id),
    UNIQUE (user_id,quote_id),
    CHECK ((state='active' AND completed_at IS NULL AND opened_count < total_count) OR
           (state='completed' AND completed_at IS NOT NULL AND opened_count=total_count))
);
CREATE UNIQUE INDEX warehouse_treasure_one_active ON warehouse_treasure_jobs(user_id) WHERE state='active';

CREATE TABLE warehouse_treasure_batches (
    user_id BIGINT NOT NULL,
    job_id TEXT NOT NULL,
    sequence INTEGER NOT NULL CHECK (sequence >= 0),
    treasure_id INTEGER NOT NULL CHECK (treasure_id > 0),
    open_count INTEGER NOT NULL CHECK (open_count BETWEEN 1 AND 99),
    draw_json TEXT NOT NULL,
    response_json TEXT,
    prepared_at TIMESTAMPTZ NOT NULL,
    settled_at TIMESTAMPTZ,
    PRIMARY KEY (user_id,job_id,sequence),
    FOREIGN KEY (user_id,job_id) REFERENCES warehouse_treasure_jobs(user_id,job_id) ON DELETE CASCADE,
    CHECK ((response_json IS NULL AND settled_at IS NULL) OR (response_json IS NOT NULL AND settled_at IS NOT NULL))
);
