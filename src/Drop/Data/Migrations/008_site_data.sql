-- Site data: a small key-value store for each artifact. The scripts of a site read and change it
-- through /__drop/data on the content domain. The data belongs to the artifact, not to a version.
CREATE TABLE site_data (
    artifact_id TEXT NOT NULL REFERENCES artifacts(id) ON DELETE CASCADE,
    key         TEXT NOT NULL,
    value       TEXT NOT NULL,
    rev         INTEGER NOT NULL,
    updated_at  INTEGER NOT NULL,
    updated_by  TEXT,
    PRIMARY KEY (artifact_id, key)
);

-- The revision counter of each artifact: each change increments it. A viewer that watches the data
-- asks for changes after a revision.
CREATE TABLE site_data_rev (
    artifact_id TEXT PRIMARY KEY REFERENCES artifacts(id) ON DELETE CASCADE,
    rev         INTEGER NOT NULL
);
