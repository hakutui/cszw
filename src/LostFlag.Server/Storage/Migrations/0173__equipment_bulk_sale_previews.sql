SET LOCAL lock_timeout = '5s';

CREATE TABLE equipment_bulk_sale_previews (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    preview_token TEXT NOT NULL CHECK (preview_token ~ '^[a-f0-9]{32}$'),
    snapshot_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    response_json TEXT NULL,
    completed_at TIMESTAMPTZ NULL,
    PRIMARY KEY (user_id, preview_token),
    CHECK (expires_at = created_at + INTERVAL '10 minutes'),
    CHECK ((response_json IS NULL) = (completed_at IS NULL))
);

ALTER TABLE equipment_sale_orders
    ADD COLUMN bulk_preview_token TEXT NULL,
    ADD CONSTRAINT fk_equipment_sale_bulk_preview FOREIGN KEY (user_id, bulk_preview_token)
        REFERENCES equipment_bulk_sale_previews(user_id, preview_token),
    DROP CONSTRAINT ck_equipment_sale_orders_auth_ids,
    ADD CONSTRAINT ck_equipment_sale_orders_auth_ids CHECK (
        jsonb_typeof(auth_ids_json) = 'array' AND
        (jsonb_array_length(auth_ids_json) BETWEEN 0 AND 500 OR bulk_preview_token IS NOT NULL));
CREATE UNIQUE INDEX ux_equipment_sale_bulk_preview
    ON equipment_sale_orders(user_id, bulk_preview_token) WHERE bulk_preview_token IS NOT NULL;
