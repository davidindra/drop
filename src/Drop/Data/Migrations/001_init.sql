-- All times are Unix milliseconds (UTC).
CREATE TABLE users (
    id            TEXT PRIMARY KEY,
    provider      TEXT NOT NULL,            -- 'oidc' | 'dev'
    subject       TEXT NOT NULL,
    username      TEXT,
    name          TEXT,
    email         TEXT,
    is_admin      INTEGER NOT NULL DEFAULT 0,
    created_at    INTEGER NOT NULL,
    last_login_at INTEGER,
    UNIQUE (provider, subject)
);

CREATE TABLE api_tokens (
    id           TEXT PRIMARY KEY,
    user_id      TEXT NOT NULL REFERENCES users(id),
    name         TEXT NOT NULL,
    token_hash   TEXT NOT NULL UNIQUE,
    prefix       TEXT NOT NULL,
    created_at   INTEGER NOT NULL,
    last_used_at INTEGER,
    expires_at   INTEGER,
    revoked_at   INTEGER
);
CREATE INDEX ix_api_tokens_user ON api_tokens(user_id);

CREATE TABLE artifacts (
    id                 TEXT PRIMARY KEY,
    slug               TEXT NOT NULL UNIQUE,
    owner_id           TEXT NOT NULL REFERENCES users(id),
    title              TEXT NOT NULL,
    kind               TEXT NOT NULL,       -- 'site' | 'files'
    kind_locked        INTEGER NOT NULL DEFAULT 0,
    visibility         TEXT NOT NULL,       -- 'private' | 'users' | 'public'
    current_version_id TEXT,
    created_at         INTEGER NOT NULL,
    updated_at         INTEGER NOT NULL,
    expires_at         INTEGER,
    deleted_at         INTEGER
);
CREATE INDEX ix_artifacts_owner ON artifacts(owner_id, updated_at);

CREATE TABLE versions (
    id          TEXT PRIMARY KEY,
    artifact_id TEXT NOT NULL REFERENCES artifacts(id),
    number      INTEGER NOT NULL,
    entry_path  TEXT,
    file_count  INTEGER NOT NULL,
    total_size  INTEGER NOT NULL,
    created_at  INTEGER NOT NULL,
    created_by  TEXT NOT NULL REFERENCES users(id),
    created_via TEXT NOT NULL,              -- 'web' | 'api'
    UNIQUE (artifact_id, number)
);

CREATE TABLE files (
    version_id   TEXT NOT NULL REFERENCES versions(id),
    path         TEXT NOT NULL,
    blob_sha256  TEXT NOT NULL,
    size         INTEGER NOT NULL,
    content_type TEXT NOT NULL,
    PRIMARY KEY (version_id, path)
);
CREATE INDEX ix_files_blob ON files(blob_sha256);

CREATE TABLE audit (
    id      INTEGER PRIMARY KEY AUTOINCREMENT,
    at      INTEGER NOT NULL,
    user_id TEXT,
    action  TEXT NOT NULL,
    target  TEXT,
    detail  TEXT
);
