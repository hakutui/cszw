CREATE TABLE IF NOT EXISTS story_chapters (
    chapter_id INTEGER PRIMARY KEY,
    title TEXT NOT NULL,
    is_released BOOLEAN NOT NULL DEFAULT FALSE
);

CREATE TABLE IF NOT EXISTS story_episodes (
    episode_id INTEGER PRIMARY KEY,
    chapter_id INTEGER NOT NULL REFERENCES story_chapters(chapter_id),
    story_data_key TEXT NOT NULL,
    sort_order INTEGER NOT NULL,
    title TEXT NOT NULL,
    is_released BOOLEAN NOT NULL DEFAULT FALSE
);

ALTER TABLE story_episodes
    DROP CONSTRAINT IF EXISTS story_episodes_chapter_id_sort_order_key;

CREATE TABLE IF NOT EXISTS story_progress (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    episode_id INTEGER NOT NULL REFERENCES story_episodes(episode_id),
    checkpoint INTEGER NOT NULL DEFAULT 0,
    is_completed BOOLEAN NOT NULL DEFAULT FALSE,
    completed_at TIMESTAMPTZ NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, episode_id)
);
