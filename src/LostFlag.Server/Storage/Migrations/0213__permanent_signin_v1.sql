SET LOCAL lock_timeout='5s';
CREATE TABLE permanent_signin_v1 (
    user_id bigint PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE,
    last_day date NOT NULL, total bigint NOT NULL CHECK(total>0),
    shown_total bigint NOT NULL DEFAULT 0 CHECK(shown_total>=0 AND shown_total<=total),
    event_id integer NOT NULL CHECK(event_id>0), step integer NOT NULL CHECK(step>0)
);
