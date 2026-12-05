# drop: development plan

**Status (2026-12-02):** Phases 0, 1, 2 and 3 are complete. drop runs on https://drop.davidindra.cz
(homelab service `drop-app`, port 33089). The migration from artifact-server and the cleanup
are complete. From phase 2, the viewer `/v/<id>`, the "files" viewer and the `drop` command are
complete. The development instance is the svc service `drop-dev` in the devenv.

drop is a simple self-hosted service to share files and HTML sites (similar to filebin.net and
Claude Artifacts). Users upload with the web user interface or with the API and get a URL. By
default, only signed-in users (Authentik OIDC) can see an artifact. The owner can make it public.

drop replaced a test deployment of
[plannotator/artifact-server](https://github.com/plannotator/artifact-server). That tool was too
complex for this purpose (comments, projects, reviews), and users could not create their own API
tokens.

## Goals and non-goals

**Goals**
- Upload one file, more files, a folder or a zip/tar.gz and get a URL.
- An HTML site with its assets (CSS, JS, images, relative paths) runs as a normal site.
- Personal API tokens that each user creates.
- Visibility: only me (default), signed-in users, public.
- A new version of the content keeps the same URL.
- Operation in Docker, the image on GHCR, few dependencies.
- The user interface in English and Czech.

**Non-goals** (not included on purpose)
- Comments, reviews, version comparison, projects, tags.
- Content edits in the browser.
- User management in drop (Authentik controls who can sign in).
- Horizontal scaling (one instance, SQLite).

## Architecture

```
                       ┌──────────────── NPM (psk-server) ─────────────────┐
 drop.davidindra.cz ───┤ application: web UI, sign-in, API, viewer          ├──┐
*.dropcontent.         │ content: only the artifact files, one subdomain each ├──┤
     davidindra.cz ────┘                                                     │  │
                                                                             ▼  ▼
                                              drop (one process, the Host header decides)
                                              ├─ SQLite  /data/drop.db
                                              └─ blobs   /data/blobs/ab/cdef…  (by SHA-256)
```

- **The domains are in the configuration.** The recommended setup has two names: the application
  `drop.davidindra.cz` and the content `<slug>.dropcontent.davidindra.cz`
  (`DROP_CONTENT_DOMAIN`). Uploaded HTML never runs on the application origin, and each artifact
  has its own origin (isolation of `localStorage`, cookies and service workers). The content on
  a subdomain of the same registrable domain is an accepted risk: it is same-site with
  `*.davidindra.cz` (CSRF through SameSite cookies, cookie injection on `davidindra.cz`, phishing).
- **A simpler setup without a wildcard: the path mode.** Without `DROP_CONTENT_DOMAIN`, the content
  is at `<app>/c/<slug>/` (or at `DROP_CONTENT_URL`, also on a different host). The identifier is
  in the path, thus one domain or `localhost:port` is sufficient. The artifacts then share one
  origin. Thus HTML and SVG get `Content-Security-Policy: sandbox …` without `allow-same-origin`
  (an opaque origin: a script cannot get cookies, `localStorage` or the application API). The
  browser treats the subresources of the sandboxed page as cross-site. Thus the content cookie
  has `SameSite=None; Secure` and `Path=/c/<slug>/`. This works only on HTTPS or localhost.
- **One process.** ASP.NET Core sends each request to the application or to the content by the
  `Host` header. Behind the proxy, `ForwardedHeaders` applies.
- **The viewer.** The official link is `/v/<id>`: the application bar and the content. A site shows
  in an iframe (`sandbox` without `allow-top-navigation`, the content permits only the application
  as a frame ancestor). A "files" artifact shows a gallery with a lightbox, players and text
  previews; the files come from `/v/<id>/f/<path>` on the application origin (inline only for
  images, video and audio, always with a CSP sandbox). A direct navigation to the content
  (`Sec-Fetch-Dest: document`) redirects to the viewer.

### Authentication

- **Browser:** OIDC (authorization code with PKCE) with Authentik, application `drop`, provider
  `drop-oidc`, redirect `https://drop.davidindra.cz/auth/callback`. drop creates the user at the
  first sign-in by `sub` and updates the name and the e-mail at each sign-in. The Authentik
  binding controls who can sign in; `DROP_ALLOWED_GROUPS`, `DROP_ADMIN_GROUPS` and
  `DROP_ADMIN_USERS` are optional. drop does not use `email_verified`; the identity is `sub`.
- **Development without SSO:** with `DROP_DEV_AUTH=true` instead of OIDC, `/login` shows a user
  selection (an existing or a new user, optionally an admin). The sign-in uses the same cookie as
  OIDC. It cannot be used with OIDC, and the server shows a warning at the start.
- **Application cookie:** `__Host-drop`, HttpOnly, Secure, SameSite=Lax. Forms have an antiforgery
  token. An API request with the cookie must send the antiforgery token in the `X-Drop-CSRF` header.
- **API tokens:** `drop_<43 base62 characters>`. The database keeps only the SHA-256, a prefix for
  display, the name, the creation time, the last use and an optional expiry. Only a web session
  can create a token (a token cannot create a different token). Header: `Authorization: Bearer …`.
- **Private content on the content domain:**
  1. `GET https://<slug>.dropcontent…/x` without a valid cookie; the artifact is not public.
  2. 302 to `https://drop.davidindra.cz/auth/grant?slug=<slug>&r=/x`.
  3. The application examines the session (else OIDC sign-in) and the permission.
  4. 302 to `https://<slug>.dropcontent…/__drop/auth?t=<grant, 60 s, slug and user>`
     (ASP.NET Data Protection, time-limited).
  5. The content sets `__Host-drop-v` (HttpOnly, Secure, valid 12 h; SameSite=None and
     Partitioned for subdomains; in the path mode `drop-v-<slug>` with `Path=/c/<slug>/`) and
     redirects to `/x`.
  - The viewer `/v/` puts the grant directly into the iframe URL. A redirect through
    `/auth/grant` in a cross-site frame possibly does not get the application cookie.
  - drop examines the permission at each request. Thus a change of the visibility or a delete
    applies immediately.
  - An API client can get private content directly with a bearer token.

### Data model (SQLite, Dapper, migrations as embedded .sql files)

```
users        id, provider, subject (unique together), username, name, email, is_admin, created_at, last_login_at
api_tokens   id, user_id, name, token_hash (unique), prefix, created_at, last_used_at, expires_at, revoked_at
artifacts    id, slug (unique, 10 characters base32 lowercase), owner_id, title, kind (site|files), kind_locked,
             visibility (private|users|public), current_version_id, created_at, updated_at, expires_at, deleted_at
versions     id, artifact_id, number, entry_path, file_count, total_size, created_at, created_by, created_via (web|api)
files        version_id, path, blob_sha256, size, content_type   (PK version_id + path)
audit        id, at, user_id, action, target, detail
```

- The blobs are content-addressed. A new version with some changed files uses only the space
  for the difference.
- **Kind:** `index.html` in the root, or one `.html` file only, gives `site`. All other uploads
  give `files`. The parameters `kind` and `entry` can override this.
- **Slug:** random, 10 characters (approximately 50 bits), a valid DNS label. It is also the
  link that nobody can guess for public artifacts.

### Content delivery

- `Content-Type` from the file extension (with `charset=utf-8` for text), `X-Content-Type-Options: nosniff`.
- `ETag` = SHA-256 of the blob, `Cache-Control: private, no-cache` (private) or `no-cache`
  (public); a conditional request gets 304.
- `Range` requests (video, large PDF files).
- A directory gives `index.html`. A missing file gives 404 (a site can have its own `404.html`).
- `files`: the root of the content shows a list of files (one file: a redirect to it).
- No CORS. `Referrer-Policy: no-referrer` on the content.

### Localization

- The code, the comments and all repository text are English (see `CLAUDE.md`). Czech text is
  only in `src/Drop/Localization/cs.json`.
- `Localization.Text` translates the English text to the language of the request: the cookie
  `drop-lang` (the switch in the header), else `Accept-Language`, else English.
- Error messages of the API (`DropException`) are English templates; the error middleware
  translates them.

### Security

- The content never runs on the application origin. drop normalizes the upload paths and
  refuses `..`, control characters and paths that are too long. It ignores absolute paths,
  symbolic links and devices in archives.
- Archives: limits for the number of entries and for the total unpacked size (zip bomb).
- Limits: `DROP_MAX_UPLOAD` (default 500 MB), the number of files per artifact.
- The database keeps tokens only as a hash.
- An audit log of the actions (create, version, visibility change, delete, tokens).
- The container runs without root, with a read-only root file system and one writable volume `/data`.

### Configuration (environment)

```
DROP_APP_URL=https://drop.davidindra.cz
DROP_CONTENT_DOMAIN=dropcontent.davidindra.cz     (without it: path mode with DROP_CONTENT_URL, default <APP>/c)
DROP_DEV_AUTH=false                               (true = development without SSO)
DROP_OIDC_ISSUER=https://sso.indrovi.cz/application/o/drop/
DROP_OIDC_CLIENT_ID=…   DROP_OIDC_CLIENT_SECRET=… (or …_FILE)
DROP_ALLOWED_GROUPS=          (empty = each user that Authentik permits)
DROP_ADMIN_GROUPS=drop-admins   DROP_ADMIN_USERS=davidindra
DROP_DATA=/data   DROP_MAX_UPLOAD=500MB   DROP_MAX_UNPACKED=2GB   DROP_MAX_FILES=10000
DROP_DEFAULT_EXPIRY=          (empty = no expiry)
```

ASP.NET Data Protection keeps the signature keys (cookies, grants) in `/data/keys`.

### Technology and repository

- .NET 10, ASP.NET Core (minimal API and Razor Pages), SQLite with Microsoft.Data.Sqlite and
  Dapper, `Microsoft.AspNetCore.Authentication.OpenIdConnect`.
- Tests: xUnit with the ASP.NET Core TestServer (integration tests). The user interface gets an
  additional test in headless Chrome during development.
- Docker: `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled`, no root.
- CI: GitHub Actions: English check, tests, image `ghcr.io/davidindra/drop` (`edge`, `sha-…`, semver).

```
src/Drop/            the application (Program.cs, DropApp.cs, Api/, Auth/, Config/, Content/, Data/,
                     Localization/, Pages/, Storage/, wwwroot/)
tests/Drop.Tests/    integration tests
tools/               drop (API client), check-english, Claude Code hook
deploy/              compose.yml, drop.env.example
docs/                PLAN.md, screenshots/
.githooks/           pre-commit and commit-msg (English check)
```

## Phases

### Phase 0: skeleton ✅
- Solution, project, test project.
- Configuration from the environment with validation at the start, health `/healthz`, logs.
- Dockerfile, CI (build and test), publication of the image to GHCR.
- Development in the devenv: svc `drop-dev` on `0.0.0.0:32089` with HTTPS, `DROP_DEV_AUTH=true`,
  path mode; the subdomain mode on a local computer with `DROP_CONTENT_DOMAIN=content.localhost`.

### Phase 1: MVP ✅
1. Request routing by Host (application, content, unknown host gives 404).
2. OIDC sign-in, users, application cookie, sign-out.
3. API tokens (web and bearer validation).
4. Storage: blobs, upload as multipart, zip, tar.gz or one file, validation of paths and limits.
5. Artifacts and versions: create, new version, metadata, delete, kind and entry.
6. Content delivery: types, ETag, Range, index.html, 404.
7. Visibility and the access transfer to the content domain (`/auth/grant`, `__drop/auth`).
8. Web: list, upload, detail (visibility, new version, delete), file list, tokens.
9. API as specified above, with `PUT /put/{filename}`.
10. Integration tests: Host routing, permissions for the three levels, tokens, zip slip, limits,
    new version with the same URL.
11. Deployment on the homelab and migration from artifact-server.

### Phase 2: convenience for agents and maintenance
- ✅ The viewer `/v/<id>` with the bar and the content in an iframe (similar to
  claude.ai/artifact/…). A direct navigation to the content redirects to it (Fetch Metadata);
  `?download=1` downloads.
- ✅ The `drop` command (`tools/drop`), a small API client, installed in WSL, psk and work.
- ✅ The viewer for "files" artifacts: an image gallery with a lightbox, players for video and
  audio, text previews, PDF files alone, download of one file or of all files as a zip
  (`/v/<id>/zip`).
- ✅ The user interface in English and Czech (`cs.json`), with the language switch.
- ✅ Smaller image previews in the gallery: WebP, 640 px maximum, made at the first request with
  SkiaSharp (MIT), EXIF orientation applied, cache in `data/thumbs`; the lightbox uses the original.
- ✅ Rendered Markdown in the "files" viewer (Markdig, raw HTML disabled, only safe link schemes,
  relative links and images point to the artifact files).
- ✅ Syntax highlighting for source code in the "files" viewer (ColorCode, MIT, on the server, light and dark colors).
- ✅ MCP endpoint `/mcp` (Streamable HTTP, API token only): `list_tags`, `create_tag`, `publish`,
  `update`, `list`, `get`, `set`, `delete`. The Access section (API tokens, MCP, CLI) shows the setup.
- ✅ Cleanup: a job each hour removes deleted and expired artifacts after `DROP_PURGE_AFTER` (30 days),
  then the blobs and previews that no file uses, and old temporary files.
- ✅ Older versions: the content of version n is at `…/__drop/v/<n>/…`, the viewer shows it with
  `/v/<id>?version=<n>`, and a restore makes a new version with the same files.
- ✅ Client-side routing (SPA) without a setting: if a site has no `404.html`, a page request for an
  unknown path without a file extension shows the entry file.
- ✅ Admin overview `/admin`: users, artifacts, versions, disk usage, the largest artifacts, the
  maintenance job (last run, start now).

- ✅ Tags: each user has own tags with a description; an artifact has more tags of its owner; only
  the owner sees them (also not an admin). Filter by tags (all must match), the tags page, the API
  (`/api/v1/tags`), the `drop` command (`--tag`, `drop tags`, `drop tag`).

### Phase 3: optional
- ✅ View statistics: the viewer page loads per day (not the owner, not the browser preloads);
  a chart of 30 days on the detail page, the most viewed artifacts on the admin page, `views` in
  the API detail.
- ✅ Backup and restore: `dotnet Drop.dll backup|restore`, scheduled backups with
  `DROP_BACKUP_DIR` (interval and number of files to keep), the status on the admin page.
- ✅ Share links: `/s/<token>` opens one artifact without an account, also a private one; optional
  password (PBKDF2, a limit for wrong passwords) and expiry; the count of uses; revoke. The detail
  page, the API (`/api/v1/artifacts/<id>/links`), MCP (`share`, `list_links`, `revoke_link`) and the
  `drop` command (`share`, `links`, `unshare`).
- ✅ Full-text search in the content (SQLite FTS5): text files, HTML without tags, notebooks; the
  list shows the file and the text with the found words.
- ✅ More previews in the "files" viewer: CSV and TSV as a table, JSON with indentation, JSON Lines,
  Jupyter notebooks, Mermaid diagrams (Markdown and `.mmd`).
- ✅ Automatic load of a new version in the viewer (`?live=1` or the button) and `drop watch`.
- ✅ Activity log for admins (`/admin/audit`, filters by the action group and the user).
- ✅ Link previews (Open Graph) for public artifacts and share links; preview robots do not use a
  share link.
- ✅ Site data (2026-12-05): a key-value store for each site (`/__drop/data.js`), shared by all
  users of the site. Read: everybody who can open the site. Change: signed-in users with access, and
  everybody for a public site; a share link of a private site only reads. Also in the REST API,
  MCP and `drop data`; the artifact page shows the data (download, delete); the activity log
  records the changes.

### Possible future work (not necessary now, decided 2026-12-01)
- Sharing with specified users or Authentik groups (today only: only me, signed-in users, public).
- Quotas per user.
- Custom domain for an artifact (CNAME).
- A custom short name instead of the random ID (`/v/q4-report`).
- A comparison of two versions (a diff for text and HTML).
- Comments on an artifact, also from persons with a share link.
- Notifications (ntfy or a webhook) when somebody opens a share link or adds a comment.
- A screenshot of the first screen as the link preview image (postponed 2026-12-04). Plan: a
  Gotenberg container next to drop (the drop image has no browser). drop sends the files of the
  version in the request, thus Gotenberg needs no access to drop. Make the screenshot (1200×630)
  in the background after a new version of a public artifact or an artifact with a share link,
  and keep it with the version. Block the local network addresses in Gotenberg
  (`--chromium-deny-list`), because the page scripts run during the screenshot.

## Migration from artifact-server (complete, 2026-12-01)

artifact-server ran on the homelab (`hl … drop`, port 33088) with the application
`drop.indrovi.cz` and the content `*.dropcontent.davidindra.cz`. drop now runs on
`drop.davidindra.cz` and took over `*.dropcontent.davidindra.cz` (the NPM wildcard host and the
certificate).

1. CI publishes `ghcr.io/davidindra/drop:edge` (anonymous pull works).
2. Authentik, provider `drop-oidc`: redirect URI `https://drop.davidindra.cz/auth/callback`.
3. DNS: `drop.davidindra.cz` resolves through the wildcard `*.davidindra.cz`.
4. Homelab: service `drop-app` (`~/homelab/drop-app/`, port 33089).
5. NPM: proxy host `drop.davidindra.cz` and `*.dropcontent.davidindra.cz` to port 33089,
   `client_max_body_size 500m`.
6. Three artifacts migrated with a script through the artifact-server API (only the current version).
7. The new `drop` command and the `CLAUDE.md` rules in the devenvs.
8. Cleanup: artifact-server stopped and removed (data backup in
   `~/homelab/backups/artifact-server-2026-12-01.tar.gz`), proxy host `drop.indrovi.cz` deleted,
   Authentik: old redirect removed, the default `email` scope mapping restored, the custom mapping
   deleted; devenv files of artifact-server removed. Old links are not redirected.
