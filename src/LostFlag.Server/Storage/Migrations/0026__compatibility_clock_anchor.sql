-- One immutable origin keeps compatibility time continuous across processes.
-- The first server start seeds the row; later starts must reuse it.
CREATE TABLE IF NOT EXISTS compatibility_clock_anchor (
    anchor_id SMALLINT PRIMARY KEY CHECK (anchor_id = 1),
    anchor_utc TIMESTAMPTZ NOT NULL
);
