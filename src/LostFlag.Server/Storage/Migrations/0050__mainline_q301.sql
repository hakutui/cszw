SET LOCAL lock_timeout = '5s';

ALTER TABLE content_release_revisions
    DROP CONSTRAINT IF EXISTS content_release_mainline_revision_text_check;

ALTER TABLE content_release_revisions
    ADD CONSTRAINT content_release_mainline_revision_text_check
    CHECK (length(btrim(mainline_revision)) BETWEEN 1 AND 256);
