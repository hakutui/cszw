CREATE TABLE IF NOT EXISTS release_versions (
    release_id TEXT PRIMARY KEY,
    product_version TEXT NOT NULL DEFAULT '1.0.0',
    server_contract TEXT NOT NULL,
    client_version TEXT NOT NULL,
    resource_version TEXT NOT NULL,
    localization_version TEXT NOT NULL,
    translation_revision TEXT NOT NULL DEFAULT 'pending',
    activities_version TEXT NOT NULL,
    generated_at TIMESTAMPTZ NOT NULL,
    registered_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

ALTER TABLE release_versions
    ADD COLUMN IF NOT EXISTS product_version TEXT NOT NULL DEFAULT '1.0.0';
ALTER TABLE release_versions
    ADD COLUMN IF NOT EXISTS translation_revision TEXT NOT NULL DEFAULT 'pending';
