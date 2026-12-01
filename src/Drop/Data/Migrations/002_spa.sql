-- SPA mode: an unknown path without a file extension shows the entry file (client-side routing).
ALTER TABLE artifacts ADD COLUMN spa INTEGER NOT NULL DEFAULT 0;
