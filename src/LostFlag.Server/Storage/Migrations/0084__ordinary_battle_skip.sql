SET LOCAL lock_timeout = '5s';

CREATE TABLE ordinary_battle_skip_operations (
    operation_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL,
    client_operation_id TEXT NULL,
    request_fingerprint TEXT NOT NULL,
    stage_id INTEGER NOT NULL,
    deck_id INTEGER NOT NULL,
    skip_num INTEGER NOT NULL,
    rule_revision TEXT NOT NULL,
    content_release_revision_id UUID NULL,
    growth_revision TEXT NOT NULL,
    skip_ticket_item_id INTEGER NOT NULL,
    stamina_cost_each INTEGER NOT NULL,
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT fk_ordinary_battle_skip_operations_user
        FOREIGN KEY (user_id)
        REFERENCES players(user_id)
        ON DELETE RESTRICT,
    CONSTRAINT fk_ordinary_battle_skip_operations_content_release_revision
        FOREIGN KEY (content_release_revision_id)
        REFERENCES content_release_revisions(revision_id)
        ON DELETE RESTRICT,
    CONSTRAINT ck_ordinary_battle_skip_operations_client_operation_id
        CHECK (
            client_operation_id IS NULL OR
            length(btrim(client_operation_id)) BETWEEN 1 AND 128),
    CONSTRAINT ck_ordinary_battle_skip_operations_request_fingerprint
        CHECK (length(btrim(request_fingerprint)) BETWEEN 1 AND 128),
    CONSTRAINT ck_ordinary_battle_skip_operations_stage_id
        CHECK (stage_id > 0),
    CONSTRAINT ck_ordinary_battle_skip_operations_deck_id
        CHECK (deck_id >= 0),
    CONSTRAINT ck_ordinary_battle_skip_operations_skip_num
        CHECK (skip_num BETWEEN 1 AND 10),
    CONSTRAINT ck_ordinary_battle_skip_operations_rule_revision
        CHECK (rule_revision = 'lostflag-ordinary-battle-skip-local/v1'),
    CONSTRAINT ck_ordinary_battle_skip_operations_growth_revision
        CHECK (length(btrim(growth_revision)) BETWEEN 1 AND 160),
    CONSTRAINT ck_ordinary_battle_skip_operations_skip_ticket_item_id
        CHECK (skip_ticket_item_id = 30000006),
    CONSTRAINT ck_ordinary_battle_skip_operations_stamina_cost_each
        CHECK (stamina_cost_each >= 0),
    CONSTRAINT ck_ordinary_battle_skip_operations_response_json
        CHECK (length(btrim(response_json)) BETWEEN 1 AND 262144),
    CONSTRAINT ck_ordinary_battle_skip_operations_completed_after_created
        CHECK (completed_at >= created_at)
);

CREATE UNIQUE INDEX ux_ordinary_battle_skip_operations_user_client_operation
    ON ordinary_battle_skip_operations (user_id, client_operation_id)
    WHERE client_operation_id IS NOT NULL;

CREATE INDEX ix_ordinary_battle_skip_operations_user_history
    ON ordinary_battle_skip_operations (user_id, completed_at DESC, operation_id DESC);

CREATE TABLE ordinary_battle_skip_runs (
    operation_id UUID NOT NULL,
    run_index INTEGER NOT NULL,
    ticket_id UUID NOT NULL,
    PRIMARY KEY (operation_id, run_index),
    CONSTRAINT uq_ordinary_battle_skip_runs_ticket UNIQUE (ticket_id),
    CONSTRAINT fk_ordinary_battle_skip_runs_operation
        FOREIGN KEY (operation_id)
        REFERENCES ordinary_battle_skip_operations(operation_id)
        ON DELETE RESTRICT,
    CONSTRAINT fk_ordinary_battle_skip_runs_ticket
        FOREIGN KEY (ticket_id)
        REFERENCES battle_tickets(ticket_id)
        ON DELETE RESTRICT,
    CONSTRAINT ck_ordinary_battle_skip_runs_run_index
        CHECK (run_index BETWEEN 1 AND 10)
);
