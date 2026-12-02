-- Share links: a link /s/<token> opens one artifact for a person without an account.
-- The link can have a password (PBKDF2 hash) and an expiry. A revoke deletes the row.
CREATE TABLE share_links (
    id            TEXT PRIMARY KEY,
    artifact_id   TEXT NOT NULL REFERENCES artifacts(id) ON DELETE CASCADE,
    token         TEXT NOT NULL UNIQUE,
    label         TEXT,
    password_hash TEXT,
    expires_at    INTEGER,
    created_by    TEXT NOT NULL,
    created_at    INTEGER NOT NULL,
    last_used_at  INTEGER,
    uses          INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX ix_share_links_artifact ON share_links (artifact_id);
