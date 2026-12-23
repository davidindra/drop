<div align="center">

# drop

**Share files and complete HTML sites with one link. Self-hosted, in one small container.**

Put a report, a dashboard, a prototype or a folder of photos online in seconds,
from the browser, the command line or your AI agent.

[Quick start](#quick-start) · [Features](#features) · [API](#api) · [MCP](#mcp) · [The `drop` command](#the-drop-command)

</div>

![drop shows a sales dashboard in the browser and a live team poll on a phone](docs/screenshots/hero.png)

## Why drop

- **A full site, not only a file.** Drop a folder with `index.html`. The CSS, the scripts, the images and the relative links work as on a normal web server.
- **Made for agents.** A CLI, a REST API and an MCP server let Claude Code and other agents publish their results and get a link back.
- **Safe for unknown HTML.** Each artifact runs on its own subdomain. A site cannot read your session or the other artifacts.
- **Private by default.** Select only me, signed-in users or public. Send a share link with a password and an expiry to persons without an account.
- **One link that stays.** Upload a new version and the link does not change. Older versions stay available.
- **Small to operate.** One container, SQLite and files on disk. Sign-in with OpenID Connect, or one local user.

## Quick start

```bash
docker run -d --name drop -p 8080:8080 -v drop-data:/data \
  -e DROP_APP_URL=http://localhost:8080 \
  -e DROP_USER=admin -e DROP_PASSWORD=change-this-password \
  ghcr.io/davidindra/drop:edge
```

Open <http://localhost:8080>, sign in and drag a folder to the page. For a server with a domain,
SSO and a separate content domain, see [Deployment](#deployment) and [Configuration](#configuration).

![Upload, publish and share from the terminal](docs/screenshots/terminal.png)

## A short tour

| | |
|---|---|
| ![All artifacts with tags, visibility and search](docs/screenshots/overview.png) | ![The same page in dark mode](docs/screenshots/overview-dark.png) |
| **Your artifacts.** Sites and files with tags, visibility and full-text search. | **Dark mode.** The interface follows the system setting. |
| ![A photo gallery of a files artifact](docs/screenshots/gallery.png) | ![A Markdown file with a Mermaid diagram and a table](docs/screenshots/markdown.png) |
| **Files get a preview.** Images in a gallery with a lightbox, video and audio players. | **Documents too.** Markdown with Mermaid diagrams, source code, CSV tables, JSON and Jupyter notebooks. |
| ![Share links with a name, a password and an expiry](docs/screenshots/share-links.png) | ![The site data of a poll site on the artifact page](docs/screenshots/site-data.png) |
| **Share links.** A link for one person or group, with a password and an expiry. Revoke it at any time. | **Site data.** A site can keep shared data at drop, for example the votes of a poll. |

## Features

- Upload a file, a folder, a zip/tar.gz or a full HTML site (web user interface or API) and get a link.
- A site with its assets (CSS, JS, images, relative paths) runs as a normal site.
- Visibility: **only me** (default), **signed-in users** or **public**.
- Share links for persons without an account, also for a private artifact. A link can have a password and an expiry, and you can revoke it.
- Link previews in chat applications (Open Graph): the title, the size, the owner and the first image, for public artifacts and share links.
- A new version of the content keeps the same link. Older versions can be shown and restored.
- Site data: a site can keep shared data (for example its settings) at drop. All users of the site see the same data.
- Full-text search in the titles and in the content (text files, HTML, Markdown, Jupyter notebooks).
- Tags with a description to sort the artifacts (each user has own tags; only the owner sees the tags of an artifact).
- Sign-in with OpenID Connect (Authentik or a different provider), or one local user with a password without SSO. Personal API tokens.
- The link opens a viewer with a bar (title, author, copy, download). The content runs in an iframe.
  The viewer tells about a new version, or loads it automatically (with `drop watch`, a site changes in the browser while you edit it).
- A "files" artifact shows a gallery with a lightbox, players for video and audio, and previews: Markdown (also with Mermaid diagrams), source code with highlighting, CSV and TSV as a table, JSON with indentation, and Jupyter notebooks.
- An admin page with the users, the disk usage, the maintenance and an activity log (sign-ins, uploads, changes, share links, API tokens).
- The user interface is in English and Czech.

The scope and the status are in [`docs/PLAN.md`](docs/PLAN.md).

## Comparison

drop is between a file host and an artifact platform. The table compares it with two similar
self-hosted projects (status 2026-12, from their README files).

| | drop | [Zipline](https://github.com/diced/zipline) | [Artifact Server](https://github.com/plannotator/artifact-server) |
|---|---|---|---|
| Main purpose | share files and HTML sites, also from agents | ShareX upload server: screenshots, files, short links | publish, review and comment on the artifacts of a team and its agents |
| HTML site with assets (CSS, JS, relative paths) | yes, on an isolated content domain | no (single files) | yes, on an isolated content domain |
| Gallery, players, text and Markdown previews | yes | yes (embeds, video thumbnails) | images and video |
| Versions with the same link | yes | no | yes |
| Comments and review | no | no | yes |
| Visibility | only me, signed-in users, public; share links with a password and an expiry | public links, password protection | private team, share links |
| Sign-in | OpenID Connect, or one local user | local users, OAuth2, 2FA, passkeys, invites | loopback owner (local), team sign-in (server) |
| API tokens, CLI | yes | yes (ShareX, API) | yes |
| MCP server for agents | yes | no | yes (and an Agent Skill) |
| Tags, folders | tags with descriptions | tags, folders | projects |
| Quotas, URL shortener, webhooks | no | yes | no |
| Stack | .NET 10, SQLite, files on disk | Node.js, PostgreSQL, disk or S3 | Node.js, SQLite or PostgreSQL, disk or S3/R2 |
| Deployment | one container | container and PostgreSQL | local, Compose, Kubernetes, Cloudflare, AWS, Google Cloud |
| License | MIT | MIT | AGPL-3.0 |

Select drop if you want one small container that shares files and full HTML sites with a link, with
SSO and an MCP server, but without team review. Select Zipline for screenshots and a ShareX
workflow. Select Artifact Server if a team reviews and comments on the artifacts of its agents.

## How it works

Uploaded HTML must not run on the origin of the application. Else it can call the API with the
session of the signed-in user. Thus drop serves the artifact content separately. The
configuration selects the mode:

| mode | setting | artifact URL | note |
|---|---|---|---|
| **subdomains** (recommended) | `DROP_CONTENT_DOMAIN=dropcontent.example.com` | `https://<id>.dropcontent.example.com/` | each artifact has its own origin; you need a wildcard DNS record and a wildcard certificate |
| **paths** (default) | none, or `DROP_CONTENT_URL=https://…/c` | `https://drop.example.com/c/<id>/` | one domain is sufficient; HTML and SVG run in a CSP sandbox (no `localStorage`, no cookies); private artifacts need HTTPS or localhost |

**Viewer.** The official link is `<APP_URL>/v/<id>`. A site shows in an iframe (`sandbox` without
`allow-top-navigation`; the content permits only the application as a frame ancestor). A "files"
artifact shows a page with a gallery, players and previews; the files come from
`/v/<id>/f/<path>`, inline only for images, video and audio, always with a CSP sandbox. When a
browser opens the content URL directly (`Sec-Fetch-Dest: document`), drop redirects it to
`/v/<id>?p=<path>`. Subresources, navigation in the iframe and API clients (curl) get no
redirect. `?download=1` downloads a file.

**Private content.** The content URL redirects to the application (`/auth/grant`). The
application examines the sign-in and the permission and issues a short-lived signed grant. The
content then sets a cookie that is valid only for that artifact. The viewer `/v/` puts the grant
directly into the iframe URL. An API client can get the content directly with
`Authorization: Bearer`. The API response contains `url` (the viewer), `contentUrl` (the content
root) and, for one file, `fileUrl`.

**Link previews.** A public viewer page has Open Graph tags. A preview robot (WhatsApp, Slack,
Telegram, Discord and others, found by the `User-Agent`) that opens a share link gets a page with the
tags, but drop does not open the link for it. Thus the robot does not use the link and does not count
as a view. A link with a password gives only "Protected link", without the title and the image.
The image of a share link comes from `/s/<token>/image`.

**Search.** An SQLite FTS5 index contains the text of the current version of each artifact: text
files, HTML without scripts, styles and tags, and the cells of Jupyter notebooks. The search
ignores diacritics and finds word prefixes. A new version replaces the text in the index. At the
start, drop indexes the artifacts that are not in the index yet. The limits are 512 KB of text for
each file and 4 MB for each artifact.

**Share links.** A share link `<APP_URL>/s/<token>` opens one artifact without a sign-in. The token
has 143 random bits. With a password, the page asks for it first and does not show the title.
The password is kept as a PBKDF2-SHA256 hash. After 10 wrong passwords in 15 minutes, the link
refuses all passwords for the rest of the 15 minutes. Then the browser gets a cookie only for the
viewer path `/v/<id>`, and the grant for the content names the link. drop examines the link at each
request, thus a revoke or an expiry stops the access immediately.

## Configuration

All settings are environment variables:

| variable | default | |
|---|---|---|
| `DROP_APP_URL` | `http://localhost:8080` | the application URL (origin only) |
| `DROP_CONTENT_DOMAIN` | – | the content domain for the subdomain mode |
| `DROP_CONTENT_URL` | `<APP_URL>/c` | the content base for the path mode |
| `DROP_OIDC_ISSUER`, `DROP_OIDC_CLIENT_ID`, `DROP_OIDC_CLIENT_SECRET` (`…_FILE`) | – | sign-in with OIDC; redirect URI `<APP_URL>/auth/callback` |
| `DROP_OIDC_SCOPES` | `openid profile email` | |
| `DROP_USER`, `DROP_PASSWORD` (`…_FILE`) | – | operation without SSO: one local user (an admin) with this user name and password; at least 8 characters, 10 sign-in attempts per 5 minutes per address |
| `DROP_DEV_AUTH` | `false` | **development only**: the user selects a name, nothing is verified |
| `DROP_ALLOWED_GROUPS` | – | who can sign in (claim `groups`); empty = each user that the identity provider permits |
| `DROP_ADMIN_GROUPS`, `DROP_ADMIN_USERS` | – | admins (groups, or user names / e-mail addresses) |
| `DROP_DATA` | `./data` (`/data` in the image) | database, files, keys |
| `DROP_MAX_UPLOAD` | `500MB` | maximum request size |
| `DROP_MAX_UNPACKED` | `2GB` | maximum size after an archive is unpacked |
| `DROP_MAX_FILES` | `10000` | maximum number of files in an artifact |
| `DROP_DEFAULT_EXPIRY` | – | default expiry (`7d`, `24h`…); empty = no expiry |
| `DROP_PURGE_AFTER` | `30d` | the maintenance job (each hour) removes deleted and expired artifacts after this time, then the unused files |
| `DROP_BACKUP_DIR` | — | the directory for the scheduled backups; empty: no scheduled backups (see Backup and restore) |
| `DROP_BACKUP_EVERY` | `1d` | the interval of the scheduled backups |
| `DROP_BACKUP_KEEP` | `7` | the number of scheduled backups to keep |

Set exactly one sign-in method: OIDC, `DROP_USER` with `DROP_PASSWORD`, or `DROP_DEV_AUTH=true`. The application does not start without one.

**Profile pictures.** If the ID token contains the claim `picture` (a URL or a `data:` URI of a
raster image), drop keeps a 128 px copy and shows it in the header. Thus the browsers do not get
the picture from a different server. Authentik does not send this claim by default. To send it,
do these steps:

1. In Authentik, create a scope mapping (Customization → Property Mappings) with the scope name
   `profile` and this expression: `return {"picture": request.user.avatar}`.
2. Add the mapping to the scopes of the drop provider.
3. Make sure that the provider includes the claims in the ID token.

drop updates the picture at each sign-in. Without the claim, the header shows the initial of the name.

The user interface language comes from the cookie `drop-lang` (the switch in the header), else
from the `Accept-Language` header, else it is English.

## API

Authentication: `Authorization: Bearer drop_…`. Each user creates tokens in the web user
interface (Access → Access tokens). The full specification is at `/api/swagger` (Swagger UI) and
`/api/openapi.json` (OpenAPI 3.1); the page Access → API shows examples.

```bash
# one file (like filebin)
curl -T report.pdf -H "Authorization: Bearer $DROP_TOKEN" https://drop.example.com/api/v1/put/report.pdf

# a folder with a site as a zip, public
(cd dist && zip -qr - .) | curl --data-binary @- -H 'Content-Type: application/zip' \
  -H "Authorization: Bearer $DROP_TOKEN" 'https://drop.example.com/api/v1/artifacts?title=Dashboard&visibility=public'

# more files (multipart; the filename is the relative path)
curl -H "Authorization: Bearer $DROP_TOKEN" -F 'files=@index.html' -F 'files=@app.js;filename=js/app.js' \
  https://drop.example.com/api/v1/artifacts

# a new version with the same link
curl -X PUT -H "Authorization: Bearer $DROP_TOKEN" -F 'files=@index.html' https://drop.example.com/api/v1/artifacts/<id>

# change the visibility, the title or the expiry
curl -X PATCH -H "Authorization: Bearer $DROP_TOKEN" -H 'Content-Type: application/json' \
  -d '{"visibility":"public"}' https://drop.example.com/api/v1/artifacts/<id>

# a share link for a person without an account: valid for 7 days, with a password
curl -H "Authorization: Bearer $DROP_TOKEN" -H 'Content-Type: application/json' \
  -d '{"label":"Client","expires":"7d","password":"…"}' https://drop.example.com/api/v1/artifacts/<id>/links
```

| method | path | |
|---|---|---|
| `POST` | `/api/v1/artifacts` | a new artifact: multipart `files`, or a body with `application/zip`, `application/gzip` (tar.gz), `application/x-tar` |
| `PUT`/`POST` | `/api/v1/put/{name}` | a new artifact from one file in the body |
| `GET` | `/api/v1/artifacts` | my artifacts (`?q=` search in the titles and the content, `?tag=` filter (all tags must match), `?all=true` for admins) |
| `GET` | `/api/v1/artifacts/{id}` | details, files, versions |
| `PUT` | `/api/v1/artifacts/{id}` | a new version (the same formats as POST) |
| `POST` | `/api/v1/artifacts/{id}/versions/{n}/restore` | restore version n as a new version |
| `PATCH` | `/api/v1/artifacts/{id}` | `title`, `visibility`, `entry`, `kind`, `expires`, `tags` (owner only) |
| `DELETE` | `/api/v1/artifacts/{id}` | delete |
| `GET`/`POST` | `/api/v1/artifacts/{id}/links` | share links / create a share link `{label, expires, password}` (all optional) |
| `DELETE` | `/api/v1/artifacts/{id}/links/{linkId}` | revoke a share link |
| `GET` | `/api/v1/artifacts/{id}/data` | the site data: `{rev, data, items}` (`items`: size, time and author of each key) |
| `GET`/`PUT`/`DELETE` | `/api/v1/artifacts/{id}/data/{key}` | one value of the site data (`PUT`: a JSON body) |
| `DELETE` | `/api/v1/artifacts/{id}/data` | delete all site data (the author or an admin) |
| `GET` | `/api/v1/me` | the current user |
| `GET`/`POST` | `/api/v1/tags` | my tags (name, description, number of artifacts) / create a tag `{name, description}` |
| `PATCH`/`DELETE` | `/api/v1/tags/{name}` | change the name or the description / delete a tag |
| `GET`/`POST`/`DELETE` | `/api/v1/tokens` | token management (web user interface only, not with a token) |

Upload options (query or form fields): `title`, `visibility` (`private`/`users`/`public`), `tags` (comma-separated; a new name creates a tag),
`kind` (`site`/`files`/`auto`), `entry` (the entry file), `expires` (`24h`, `7d`, `never`),
`unpack=1` (unpack an uploaded .zip/.tar.gz in a multipart request).

Unknown paths in a site: if the site has a `404.html`, drop shows it with the status 404. Else a page
request for a path without a file extension shows the entry file. Thus a single-page application with
client-side routing works without a setting (the same rule as Cloudflare Pages).

drop finds the kind automatically: `index.html` in the root, or one HTML file only, is a site.
All other uploads are files. A common root folder (`dist/…`) is removed from the paths. The
API returns error messages in the language of the `Accept-Language` header.

## Site data

A site can keep a small key-value store (JSON values) at drop, for example the settings of a
generator. All users of the site see the same data, and a new version of the site keeps it.
The scripts of the site use the API on the content origin, thus a site can use only its own data:

```html
<script src="/__drop/data.js"></script>
<script>
  const settings = await drop.get("settings", { rows: 5 });   // the value, or the fallback
  await drop.set("settings", { ...settings, rows: 6 });        // save (the last save wins)
  await drop.update("counter", (n) => (n ?? 0) + 1);           // a safe change of shared data
  drop.watch((data) => render(data.settings));                 // also the changes of other users
  const { user, canWrite } = await drop.me();
</script>
```

| method | path (on the content origin of the site) | |
|---|---|---|
| `GET` | `/__drop/data` | all data: `{rev, data: {key: value}}`; `?since=<rev>` returns only `{rev}` if nothing changed |
| `GET`/`PUT`/`DELETE` | `/__drop/data/{key}` | one value (JSON); `PUT` needs `Content-Type: application/json`, `If-Match` with the `ETag` prevents a lost change (412) |
| `GET` | `/__drop/me` | the current user and if the user can change the data |

Access: everybody who can open the site can read the data. Signed-in users with access can change it.
For a public site, also a person without a sign-in can change it. A person with a share link of a
private site can only read it. A change must come from the site itself (`Sec-Fetch-Site`/`Origin`),
because the sites are subdomains of one domain. Limits: 64 kB for a value, 1 MB and 1000 keys for a site.
Site data needs the subdomain mode (`DROP_CONTENT_DOMAIN`); in the path mode only API clients with a token can use it.

The artifact page shows the data, with a download as JSON and a button that deletes all data. The
activity log records each change. The REST API (`/api/v1/artifacts/{id}/data`), the MCP tools
`data_get`, `data_set`, `data_delete` and the command `drop data` read and change the data with a token.

## MCP

drop has an MCP server at `<APP_URL>/mcp` (Streamable HTTP). It accepts only an API token, not the
sign-in cookie. Tools: `list_tags`, `create_tag`, `publish` (files as text or base64), `update`,
`list`, `get`, `set`, `delete`, `share`, `list_links`, `revoke_link`, `data_get`, `data_set`, `data_delete`. The web user interface shows the setup (Access → MCP).

```bash
claude mcp add --transport http drop https://drop.example.com/mcp --header "Authorization: Bearer $DROP_TOKEN"
```

## The `drop` command

[`tools/drop`](tools/drop) is a small API client (bash, `curl`, `tar`, `python3`):

```bash
drop report.pdf                      # prints https://drop.example.com/v/<id>
drop ./dist --name "Dashboard" --public
drop ./dist --update <id>            # a new version; the link stays the same
drop watch ./dist --update <id>      # a new version after each change; <APP_URL>/v/<id>?live=1 loads it
drop ./dist --tag report --tag 2026  # tags; a new name creates a tag
drop tags · drop tag report "Weekly reports"
drop ls · drop info <id> · drop set <id> --private · drop rm <id>
drop share <id> --expires 7d --password …   # a share link; drop links <id>, drop unshare <id> <link-id>
drop data <id> [key] · drop data <id> settings '{"rows":5}' · drop data <id> key --delete   # site data
```

Settings: `DROP_SERVER`, the token in `DROP_TOKEN` or in the file `~/.config/drop/token`. The server
gives the command with its own address as the default at `<APP_URL>/cli/drop` (Access → CLI).

## Development

```bash
git config core.hooksPath .githooks   # enable the checks (see CLAUDE.md)
dotnet test
DROP_DEV_AUTH=true DROP_APP_URL=http://localhost:5000 ASPNETCORE_URLS=http://localhost:5000 dotnet run --project src/Drop
# subdomain mode on a local computer (Chrome and Firefox resolve *.localhost to the loopback address):
DROP_DEV_AUTH=true DROP_APP_URL=http://localhost:5000 DROP_CONTENT_DOMAIN=content.localhost ASPNETCORE_URLS=http://localhost:5000 dotnet run --project src/Drop
```

All repository content is English. Czech text is permitted only in the translation file
`src/Drop/Localization/cs.json`. See [`CLAUDE.md`](CLAUDE.md) for the rules and the checks.

## Deployment

GitHub Actions builds the image `ghcr.io/davidindra/drop` (`edge` from `main`, semver from
the `v*` tags). The example is in [`deploy/`](deploy/): `compose.yml` and `drop.env.example`. The
reverse proxy must send the application name and `*.<content domain>` to the container (port
8080). It must send the `Host` header without a change and set `X-Forwarded-Proto`. Its body size
limit must be at least `DROP_MAX_UPLOAD` (in nginx: `client_max_body_size`). The data is in
`/data`: the database, the files and the keys for the cookie signatures.

### Backup and restore

A backup is one `.tar.gz` file. It contains a consistent copy of the database (SQLite
`VACUUM INTO`), the files that the database uses and the keys. The previews are not in it, because
drop makes them again. You can make a backup while drop runs.

- Scheduled backups: set `DROP_BACKUP_DIR` (for example `/data/backups` or a separate volume).
  `DROP_BACKUP_EVERY` sets the interval (default `1d`) and `DROP_BACKUP_KEEP` the number of files
  to keep (default `7`). The admin page shows the last backup.
- Manual backup: `docker compose exec drop dotnet Drop.dll backup /data/backups/now.tar.gz`.
- Restore: stop drop, then run the command with the same volume and start drop again:

```bash
docker compose stop drop
docker compose run --rm -v "$PWD/drop-backup.tar.gz:/restore.tar.gz:ro" drop restore /restore.tar.gz --force
docker compose start drop
```

Without `--force`, the restore does not replace an existing database. The restore first extracts
and examines the archive, thus a bad archive does not change the data.

## License

[MIT](LICENSE)

The file `src/Drop/Vendor/mermaid-*.min.js.gz` is [Mermaid](https://github.com/mermaid-js/mermaid) (MIT, see `src/Drop/Vendor/mermaid.LICENSE`). drop sends it only to pages with a diagram.
