-- View statistics: the number of viewer page loads per artifact and day (UTC, yyyy-mm-dd).
CREATE TABLE artifact_views (
    artifact_id TEXT NOT NULL REFERENCES artifacts(id) ON DELETE CASCADE,
    day         TEXT NOT NULL,
    views       INTEGER NOT NULL,
    PRIMARY KEY (artifact_id, day)
);
