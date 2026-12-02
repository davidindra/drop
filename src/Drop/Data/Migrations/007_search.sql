-- Full-text search in the content of the current version of each artifact.
-- remove_diacritics 2: a search for "cesky" also finds the word with diacritics.
CREATE VIRTUAL TABLE search_text USING fts5(
    artifact_id UNINDEXED,
    path UNINDEXED,
    body,
    tokenize = 'unicode61 remove_diacritics 2'
);

-- The version that is in the index for each artifact. A start of the application indexes the others.
CREATE TABLE search_state (
    artifact_id TEXT PRIMARY KEY REFERENCES artifacts(id) ON DELETE CASCADE,
    version_id  TEXT NOT NULL
);

-- The FTS table cannot have a foreign key, thus a trigger removes the text of a purged artifact.
CREATE TRIGGER search_text_purge AFTER DELETE ON artifacts BEGIN
    DELETE FROM search_text WHERE artifact_id = old.id;
END;

-- The audit page shows the newest entries first and can filter by user.
CREATE INDEX ix_audit_user ON audit(user_id, id);
