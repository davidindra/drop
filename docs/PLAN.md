# drop — plán vývoje

**Stav (2026-12-01):** fáze 0 a 1 hotové, běží na https://drop.davidindra.cz (homelab
`hl … drop-app`, port 33089). Přechod z artifact-serveru proveden (body 1–7), zbývá úklid (bod 8).
Z fáze 2 hotový prohlížeč `/v/<id>` a příkaz `drop`. Vývojová instance: svc `drop-dev` v devenvu.

Jednoduchá self-hosted služba pro sdílení souborů a HTML webů (obdoba filebin.net a
Claude Artifacts). Nahrává se přes web nebo API, výsledkem je URL; prohlížení je ve výchozím
stavu jen pro přihlášené (Authentik OIDC), artefakt jde zveřejnit.

Nahrazuje zkušební nasazení [plannotator/artifact-server](https://github.com/plannotator/artifact-server),
které je pro tenhle účel zbytečně složité (komentáře, projekty, revize) a nemá samoobslužné
API tokeny.

## Cíle a ne-cíle

**Cíle**
- nahrání jednoho souboru, více souborů, složky nebo zipu/tar.gz → URL
- HTML web s příslušenstvím (CSS, JS, obrázky, relativní cesty) běží jako normální web
- osobní API tokeny, které si uživatel vygeneruje sám
- viditelnost: jen já / přihlášení uživatelé (výchozí) / veřejně
- nová verze obsahu na stejné URL
- provoz v Dockeru, image na GHCR, minimum závislostí

**Ne-cíle** (vědomě vynecháno)
- komentáře, revize, porovnávání verzí, projekty, tagy
- editace obsahu v prohlížeči
- vlastní správa uživatelů (kdo smí dovnitř, řeší Authentik)
- horizontální škálování (jedna instance, SQLite)

## Architektura

```
                       ┌──────────────── NPM (psk-server) ────────────────┐
 drop.davidindra.cz ───┤ aplikace: web UI, přihlášení, API, přehledy        ├──┐
*.dropcontent.         │ obsah: jen soubory artefaktů, každý na své subdoméně├──┤
     davidindra.cz ────┘                                                    │  │
                                                                         ▼  ▼
                                               drop (jeden proces, rozlišuje podle Host)
                                               ├─ SQLite  /data/drop.db
                                               └─ bloby   /data/blobs/ab/cdef…  (podle SHA-256)
```

- **Domény jsou v konfiguraci.** Doporučený provoz jsou dvě jména: aplikace
  `drop.davidindra.cz`, obsah `<slug>.dropcontent.davidindra.cz` (`DROP_CONTENT_DOMAIN`).
  Nahrané HTML tak nikdy neběží na originu aplikace a každý artefakt má vlastní origin
  (izolace `localStorage`, cookies, Service Workerů). Obsah na subdoméně stejné
  registrovatelné domény je vědomě přijaté riziko (same-site s `*.davidindra.cz`: CSRF přes
  SameSite cookies, podstrčení cookies na `davidindra.cz`, phishing).
- **Jednodušší provoz bez wildcardu: režim cest.** Bez `DROP_CONTENT_DOMAIN` je obsah na
  `<app>/c/<slug>/` (nebo `DROP_CONTENT_URL`, i na jiném hostu). Identifikátor je v cestě,
  takže stačí jedna doména nebo `localhost:port`. Artefakty pak sdílejí origin, proto se HTML
  a SVG servíruje s `Content-Security-Policy: sandbox …` bez `allow-same-origin` (opaque
  origin: skript nesáhne na cookies, `localStorage` ani API aplikace). Podzdroje sandboxované
  stránky jsou pro prohlížeč cross-site, proto cookie obsahu má `SameSite=None; Secure` a
  `Path=/c/<slug>/`; to funguje jen na HTTPS nebo localhost.
- **Jeden proces.** ASP.NET Core rozdělí požadavky podle hlavičky `Host`
  (`DROP_APP_HOST` vs. `*.DROP_CONTENT_DOMAIN`). Za proxy `ForwardedHeaders`.

### Autentizace

- **Prohlížeč:** OIDC (authorization code + PKCE) proti Authentiku. Lze znovu použít
  existující aplikaci `drop` / provider `drop-oidc`, jen s redirectem
  `https://drop.davidindra.cz/auth/callback`.
- **Vývoj bez SSO:** `DROP_DEV_AUTH=true` místo OIDC ukáže na `/login` výběr uživatele
  (existující nebo nový, volitelně správce); přihlášení se nese ve stejné cookie jako po OIDC.
  S OIDC nejde kombinovat a server při startu varuje.
  Uživatel se založí při prvním přihlášení podle `sub`, údaje (jméno, e-mail, `groups`) se
  aktualizují při každém přihlášení. Kdo smí dovnitř, určuje binding aplikace v Authentiku;
  volitelně navíc `DROP_ALLOWED_GROUPS` a `DROP_ADMIN_GROUPS`. Na `email_verified`
  nezáleží, identita je `sub`.
- **Cookie aplikace:** `__Host-drop`, HttpOnly, Secure, SameSite=Lax; formuláře
  s antiforgery tokenem.
- **API tokeny:** `drop_<32 B base62>`; uloží se jen SHA-256, prefix na zobrazení, název,
  vytvoření, poslední použití, volitelná expirace. Vytvořit token jde jen z webové session
  (token si nevyrobí další token). Hlavička `Authorization: Bearer …`.
- **Soukromý obsah na obsahové doméně:**
  1. `GET https://<slug>.dropcontent…/x` bez platné cookie, artefakt není veřejný
  2. → 302 `https://drop.davidindra.cz/auth/grant?slug=<slug>&r=/x`
  3. aplikace ověří session (jinak OIDC login) a oprávnění
  4. → 302 `https://<slug>.dropcontent…/__drop/auth?t=<grant, 60 s, slug+uživatel>`
     (ASP.NET Data Protection, time-limited)
  5. obsah nastaví `__Host-drop-v` (HttpOnly, Secure, SameSite=Lax, jen tahle subdoména,
     platnost 12 h; v režimu cest `drop-v-<slug>` s `Path=/c/<slug>/`) a přesměruje na `/x`
  - oprávnění se ověřuje u každého požadavku (levný dotaz s cache), takže změna
    viditelnosti nebo smazání platí hned
  - API klient může soukromý obsah stáhnout přímo s Bearer tokenem

### Datový model (SQLite, EF Core + migrace)

```
users        id, oidc_sub (unique), email, name, groups_json, is_admin, created_at, last_login_at
api_tokens   id, user_id, name, token_hash (unique), prefix, created_at, last_used_at, expires_at, revoked_at
artifacts    id, slug (unique, 10 znaků base32 lowercase), owner_id, title, kind (site|files),
             visibility (owner|users|public), current_version_id, created_at, updated_at,
             expires_at, deleted_at
versions     id, artifact_id, number, entry_path, file_count, total_size, created_at, created_via (web|api)
files        version_id, path, blob_sha256, size, content_type   (PK version_id+path)
blobs        sha256, size, ref_count?  → nebo GC dotazem nad files
```

- Bloby jsou adresované obsahem, takže nová verze s několika změněnými soubory zabere
  jen rozdíl.
- **Druh** se odvodí: `index.html` v kořeni nebo jediný `.html` soubor → `site`, jinak
  `files`. Jde přepsat parametrem `kind`, stejně jako `entry`.
- **Slug** je náhodný, dlouhý 10 znaků (≈ 50 bitů), platný DNS label; je zároveň
  „neuhodnutelný odkaz“ pro veřejné artefakty.

### Obsluha obsahu

- `Content-Type` podle přípony (+ `charset=utf-8` u textu), `X-Content-Type-Options: nosniff`
- `ETag` = SHA-256 blobu, `Cache-Control: private, no-cache` (soukromé) nebo
  `public, max-age=60` (veřejné); podmíněné požadavky → 304
- `Range` požadavky (video, velká PDF)
- adresář → `index.html`; chybějící soubor → 404 (u `site` vlastní `404.html`, pokud existuje)
- `files`: kořen obsahové domény ukáže jednoduchý přehled souborů (nebo přesměruje
  na přehled v aplikaci, viz MVP)
- žádné CORS; `Referrer-Policy: no-referrer` na obsahu

### API (`/api/v1`, Bearer token nebo webová session)

```
POST   /artifacts              multipart files[] (filename = relativní cesta) | application/zip | application/gzip (tar)
                               + volitelně title, visibility, kind, entry, expires_in
                               → 201 {id, slug, url, manage_url, version}
GET    /artifacts              moje artefakty
GET    /artifacts/{slug}       metadata + seznam souborů aktuální verze
PUT    /artifacts/{slug}       nová verze obsahu (stejné formáty jako POST); URL se nemění
PATCH  /artifacts/{slug}       title, visibility, entry, expires_at
DELETE /artifacts/{slug}
PUT    /put/{filename}         rychlý filebin: tělo = soubor → 201 {url}
GET    /tokens | POST /tokens | DELETE /tokens/{id}   jen z webové session
GET    /me
```

Příklady:
```bash
curl -T report.pdf -H "Authorization: Bearer $DROP_TOKEN" https://drop.indrovi.cz/api/v1/put/report.pdf
(cd dist && zip -qr - .) | curl --data-binary @- -H 'Content-Type: application/zip' \
     -H "Authorization: Bearer $DROP_TOKEN" 'https://drop.indrovi.cz/api/v1/artifacts?title=Dashboard'
```

### Web (Razor Pages, server-side, minimum JS)

- **Moje artefakty:** seznam (název, druh, viditelnost, velikost, upraveno), hledání
- **Nahrát:** drag & drop souborů i složky (`webkitdirectory`), zip, název, viditelnost
- **Detail:** odkaz s tlačítkem Kopírovat, přepínač viditelnosti, platnost, název,
  nahrát novou verzi, soubory, historie verzí, smazat (náhled v iframe → fáze 2)
- **Přehled souborů** (druh `files`): ve stylu filebinu, velikosti, stažení jednotlivě
- **API tokeny:** vytvořit (token se ukáže jednou), seznam, zneplatnit
- **Admin** (`DROP_ADMIN_GROUPS` / `DROP_ADMIN_USERS`): v MVP přepínač „všech uživatelů“
  v seznamu a správa cizích artefaktů; přehled uživatelů a místa na disku → fáze 2

### Bezpečnost

- obsah nikdy na originu aplikace; cesty z uploadu normalizované, odmítnout `..`,
  absolutní cesty, symlinky, zařízení, NUL, příliš dlouhé cesty
- archivy: limit počtu položek, celkové rozbalené velikosti a poměru komprese (zip bomb)
- limity: `DROP_MAX_UPLOAD` (výchozí 500 MB), limit souborů na artefakt
- tokeny v DB jen jako hash, porovnání v konstantním čase; podpisový klíč HMAC z
  `DROP_SIGNING_KEY` (nebo vygenerovaný do `/data/secrets`)
- auditní log akcí (vytvoření, verze, změna viditelnosti, smazání, tokeny)
- kontejner bez roota, read-only rootfs, jediný zapisovatelný volume `/data`

### Konfigurace (env)

```
DROP_APP_URL=https://drop.davidindra.cz
DROP_CONTENT_DOMAIN=dropcontent.davidindra.cz     (bez ní režim cest: DROP_CONTENT_URL, výchozí <APP>/c)
DROP_DEV_AUTH=false                               (true = vývoj bez SSO)
DROP_OIDC_ISSUER=https://sso.indrovi.cz/application/o/drop/
DROP_OIDC_CLIENT_ID=…   DROP_OIDC_CLIENT_SECRET=… (nebo …_FILE)
DROP_ALLOWED_GROUPS=          (prázdné = stačí přihlášení přes Authentik)
DROP_ADMIN_GROUPS=drop-admins   DROP_ADMIN_USERS=davidindra
DROP_DATA=/data   DROP_MAX_UPLOAD=500MB   DROP_MAX_UNPACKED=2GB   DROP_MAX_FILES=10000
DROP_DEFAULT_EXPIRY=          (prázdné = nikdy)
```
Podpisové klíče (cookies, granty) spravuje ASP.NET Data Protection v `/data/keys`.

### Technologie a repo

- .NET 10, ASP.NET Core (minimal API + Razor Pages), SQLite přes Microsoft.Data.Sqlite + Dapper
  (migrace jako vložené .sql soubory),
  `Microsoft.AspNetCore.Authentication.OpenIdConnect`
- testy: xUnit + `WebApplicationFactory` (integrační), falešný OIDC v testech
- Docker: `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled`, non-root
- CI: GitHub Actions → test → build → `ghcr.io/davidindra/drop:<semver>` + `:sha-…`

```
src/Drop/            aplikace (Program.cs, Endpoints/, Pages/, Content/, Storage/, Auth/)
tests/Drop.Tests/    integrační testy
deploy/              compose.yml, .env.example, poznámky k NPM a Authentiku
docs/                PLAN.md, API.md
.github/workflows/   ci.yml, release.yml
```

## Fáze

### Fáze 0 — kostra (½ dne) ✅
- solution, projekt, testovací projekt, `Directory.Build.props`, `.editorconfig`
- konfigurace z env s validací při startu, health `/healthz`, strukturované logy
- Dockerfile, CI (build + test), publikace image do GHCR
- vývoj v devenvu: svc `drop-dev` na `0.0.0.0:32089`, `DROP_DEV_AUTH=true`, režim cest
  (`http://localhost:32089/c/<slug>/`); režim subdomén lokálně přes `DROP_CONTENT_DOMAIN=content.localhost`

### Fáze 1 — MVP (2–3 dny) ✅
1. směrování podle Host (aplikace / obsah / neznámý host → 404)
2. OIDC přihlášení, uživatelé, cookie aplikace, odhlášení
3. API tokeny (web + ověřování Bearer)
4. úložiště: bloby, upload multipart / zip / tar.gz / jeden soubor, validace cest a limitů
5. artefakty a verze: vytvořit, nová verze, metadata, smazat, odvození druhu a entry
6. obsluha obsahu: typy, ETag, Range, index.html, 404
7. viditelnost a předání oprávnění na obsahovou doménu (`/auth/grant`, `__drop/auth`)
8. web: seznam, nahrát, detail (viditelnost, nová verze, smazat), přehled souborů, tokeny
9. API podle specifikace výše včetně `PUT /put/{filename}`
10. integrační testy: směrování podle Host, oprávnění pro všechny tři úrovně, tokeny,
    zip-slip, limity, nová verze na stejné URL
11. nasazení na homelab (compose, NPM: `drop.davidindra.cz` + `*.dropcontent.davidindra.cz`
    s wildcard certifikátem), přepnutí z artifact-serveru ✅

**MVP je hotové, když:** přihlásím se přes Authentik, vygeneruju token, `curl -T` vrátí URL,
složka s webem se zobrazí včetně podsouborů, soukromý artefakt bez přihlášení nevidím,
po přepnutí na veřejný ano, nová verze je na stejné URL, a všechno běží z image z GHCR.

### Fáze 2 — pohodlí pro agenty a údržba (1–2 dny)
- ✅ prohlížeč `/v/<id>` s lištou a obsahem v iframu (obdoba claude.ai/artifact/…); přímé
  otevření adresy obsahu se na něj přesměruje (Fetch Metadata), `?download=1` stáhne
- **MCP endpoint** `/mcp` (Streamable HTTP, Bearer token): `publish`, `update`, `list`,
  `get`, `set_visibility`, `delete`; registrace do Claude Code
- ✅ příkaz `drop` (`tools/drop`) jako tenký klient nad API, rozdaný do WSL, psk a work (tokeny dodá David)
- expirace artefaktů + úklid (prošlé artefakty, nereferencované bloby)
- prohlížení starších verzí (`https://<slug>…/__drop/v/<n>/…` nebo vlastní host verze)
- ✅ prohlížeč pro artefakty typu soubory: galerie obrázků s lightboxem, přehrávače videa a zvuku,
  náhled textů, PDF samostatně, stažení jednotlivě i jako zip (`/v/<id>/zip`); soubory jdou přes
  app endpoint `/v/<id>/f/<cesta>` (inline jen obrázky/video/zvuk, vždy CSP sandbox)
- režim SPA (fallback na `index.html`)
- Markdown vykreslený, zdrojáky se zvýrazněním
- zmenšené náhledy obrázků v galerii (dnes plné rozlišení)
- přehled pro správce: uživatelé, místo na disku

### Fáze 3 — volitelně
- statistiky zobrazení
- záloha (SQLite `VACUUM INTO` + bloby, případně Litestream), obnova
- heslem chráněné odkazy, platnost odkazu

### Někdy v budoucnu (zatím nepotřebujeme, rozhodnuto 2026-12-01)
- sdílení konkrétním uživatelům / skupinám Authentiku (dnes jen jen já / přihlášení / veřejně)
- kvóty na uživatele
- vlastní doména artefaktu (CNAME)

## Přechod z artifact-serveru a úklid starých domén

Dnes: artifact-server na homelabu (`hl … drop`, port 33088), aplikace `drop.indrovi.cz`,
obsah `*.dropcontent.davidindra.cz`. Cíl: vlastní drop na `drop.davidindra.cz` +
`*.dropcontent.davidindra.cz` (wildcard host i certifikát v NPM už existují a převezmou se).

1. CI: push do `davidindra/drop` → image `ghcr.io/davidindra/drop:edge` (balíček na GHCR nastavit
   jako veřejný, nebo na homelabu `docker login ghcr.io`)
2. Authentik, provider `drop-oidc`: redirect URI `https://drop.davidindra.cz/auth/callback`
   (starý `https://drop.indrovi.cz/auth/callback` zatím nechat kvůli artifact-serveru)
3. DNS: `drop.davidindra.cz` → psk-server (`*.dropcontent.davidindra.cz` už je)
4. homelab: nový compose pro drop (`deploy/compose.yml`, `drop.env` podle `deploy/drop.env.example`),
   vlastní port, data v `~/homelab/drop-app/data` (nebo jinde mimo artifact-server)
5. NPM: nový proxy host `drop.davidindra.cz` → nový kontejner; proxy host
   `*.dropcontent.davidindra.cz` přepnout z portu 33088 na nový kontejner (tím přestane fungovat
   obsah v artifact-serveru); u obou `client_max_body_size 500m`
6. převést, co stojí za to (malý skript přes API artifact-serveru), jinak začít načisto
7. příkaz `drop` v devenvu přepsat na nové API a upravit sekci „Artefakty a sdílení souborů“
   v `CLAUDE.md` (`~/.config/drop/apikey` → token `drop_…` z nového webu)
Stav 2026-12-01: body 1–7 hotové (drop-app na homelabu, port 33089; 3 artefakty převedené, mapa
v `projects/artifact-server/migrace-odkazy.json` v devenvu personal; nový příkaz `drop`).

8. **úklid** (proveden hned, staré odkazy se neřeší):
   - homelab: zastavit a odstranit artifact-server (`hl stop drop`, `~/homelab/drop/`), zálohu dat ponechat
   - NPM: smazat proxy host `drop.indrovi.cz`
   - DNS: smazat `drop.indrovi.cz` (a `dropcontent.indrovi.cz`, pokud vznikl)
   - Authentik, provider `drop-oidc`: odebrat redirect `drop.indrovi.cz`, vrátit výchozí scope
     mapping `email` (vlastní mapping s `email_verified: True` nový drop nepotřebuje) a smazat ho
   - ✅ devenv personal: `projects/artifact-server/`, `services/drop.toml.presunuto-na-homelab`,
     `.envcreds/drop.env`, `.envcreds/drop-apikey`, starý CLI a klíč, řádek v `CLAUDE.md` (2026-12-01)
   - ostatní devenvy: nový příkaz `drop` (`tools/drop`) a vlastní token místo artifact-server CLI
