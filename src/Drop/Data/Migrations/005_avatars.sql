-- Profile pictures from the identity provider (the OIDC claim "picture").
-- drop keeps a small copy, thus the browsers do not get the picture from a different server.
ALTER TABLE users ADD COLUMN avatar_at INTEGER;
CREATE TABLE user_avatars (
    user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
    image   BLOB NOT NULL
);
