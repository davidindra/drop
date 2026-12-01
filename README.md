# drop

Jednoduchá self-hosted služba pro sdílení souborů a HTML webů. Něco mezi
[filebin.net](https://filebin.net) a Claude Artifacts:

- nahraješ soubor, složku, zip/tar.gz nebo celý HTML web (web i API) a dostaneš odkaz
- web s příslušenstvím (CSS, JS, obrázky, relativní cesty) běží jako normální web
- viditelnost: **jen já** / **přihlášení uživatelé** (výchozí) / **veřejně**
- nová verze obsahu na stejném odkazu
- přihlášení přes OpenID Connect (Authentik apod.), osobní API tokeny
- jeden kontejner, SQLite a soubory na disku
- odkaz vede na prohlížeč s lištou (název, autor, kopírovat, stáhnout), obsah běží v iframu

![Přehled artefaktů](docs/screenshots/prehled.png)

| Nahrávání | Prohlížeč artefaktu |
|---|---|
| ![Nahrávání: náhled toho, co se nahraje, a volba viditelnosti](docs/screenshots/nahravani.png) | ![Prohlížeč: lišta a obsah v iframu](docs/screenshots/prohlizec.png) |
| **Detail a správa** | **Tmavý režim** |
| ![Detail artefaktu: odkaz, viditelnost, platnost, nová verze](docs/screenshots/detail.png) | ![Přehled v tmavém režimu](docs/screenshots/prehled-tmavy.png) |

Plán a rozsah: [`docs/PLAN.md`](docs/PLAN.md).

## Jak to funguje

Nahrané HTML nesmí běžet na originu aplikace, jinak by mohlo jménem přihlášeného uživatele
volat API. Obsah artefaktů se proto servíruje odděleně. Způsob určuje konfigurace:

| režim | nastavení | adresa artefaktu | poznámka |
|---|---|---|---|
| **subdomény** (doporučeno) | `DROP_CONTENT_DOMAIN=dropcontent.example.com` | `https://<id>.dropcontent.example.com/` | každý artefakt má vlastní origin; potřeba wildcard DNS a certifikát |
| **cesty** (výchozí) | nic, nebo `DROP_CONTENT_URL=https://…/c` | `https://drop.example.com/c/<id>/` | jedna doména; HTML a SVG běží v CSP sandboxu (bez `localStorage` a cookies), soukromé artefakty vyžadují HTTPS nebo localhost |

**Prohlížeč:** oficiální odkaz je `<APP_URL>/v/<id>`: lišta (název, autor, viditelnost, kopírovat,
stáhnout, celá obrazovka, správa) a obsah v iframu (`sandbox` bez `allow-top-navigation`, obsah
povoluje vložení jen do aplikace přes `frame-ancestors`). Když prohlížeč otevře adresu obsahu
přímo jako stránku (`Sec-Fetch-Dest: document`), přesměruje se na `/v/<id>?p=<cesta>`. Podzdroje,
navigace uvnitř iframu a API klienti (curl) se nepřesměrují; `?download=1` soubor stáhne.

Soukromý obsah: obsahová adresa přesměruje na aplikaci (`/auth/grant`), ta ověří přihlášení
a oprávnění a vrátí krátkodobý podepsaný grant; obsah z něj nastaví cookie platnou jen pro
daný artefakt (v prohlížeči `/v/` je grant rovnou v adrese iframu). API klient může obsah
stáhnout přímo s `Authorization: Bearer`. Odpověď API obsahuje `url` (prohlížeč), `contentUrl`
(kořen obsahu) a u jednoho souboru `fileUrl`.

## Konfigurace

Všechno přes proměnné prostředí:

| proměnná | výchozí | |
|---|---|---|
| `DROP_APP_URL` | `http://localhost:8080` | adresa aplikace (jen origin) |
| `DROP_CONTENT_DOMAIN` | – | doména pro obsah v režimu subdomén |
| `DROP_CONTENT_URL` | `<APP_URL>/c` | báze obsahu v režimu cest |
| `DROP_OIDC_ISSUER`, `DROP_OIDC_CLIENT_ID`, `DROP_OIDC_CLIENT_SECRET` (`…_FILE`) | – | přihlášení přes OIDC; redirect URI `<APP_URL>/auth/callback` |
| `DROP_OIDC_SCOPES` | `openid profile email` | |
| `DROP_DEV_AUTH` | `false` | **jen pro vývoj**: přihlášení výběrem uživatele bez ověření |
| `DROP_ALLOWED_GROUPS` | – | kdo smí dovnitř (claim `groups`); prázdné = každý, koho pustí IdP |
| `DROP_ADMIN_GROUPS`, `DROP_ADMIN_USERS` | – | správci (skupiny, nebo uživatelská jména / e-maily) |
| `DROP_DATA` | `./data` (`/data` v image) | databáze, soubory, klíče |
| `DROP_MAX_UPLOAD` | `500MB` | maximální velikost požadavku |
| `DROP_MAX_UNPACKED` | `2GB` | maximální velikost po rozbalení archivu |
| `DROP_MAX_FILES` | `10000` | maximální počet souborů v artefaktu |
| `DROP_DEFAULT_EXPIRY` | – | výchozí platnost (`7d`, `24h`…); prázdné = nevyprší |

Musí být nastavené buď OIDC, nebo `DROP_DEV_AUTH=true`.

## API

Autentizace `Authorization: Bearer drop_…` (token si uživatel vytvoří ve webu v sekci API tokeny).

```bash
# jeden soubor (filebin)
curl -T report.pdf -H "Authorization: Bearer $DROP_TOKEN" https://drop.example.com/api/v1/put/report.pdf

# složka s webem jako zip, rovnou veřejně
(cd dist && zip -qr - .) | curl --data-binary @- -H 'Content-Type: application/zip' \
  -H "Authorization: Bearer $DROP_TOKEN" 'https://drop.example.com/api/v1/artifacts?title=Dashboard&visibility=public'

# více souborů (multipart, filename = relativní cesta)
curl -H "Authorization: Bearer $DROP_TOKEN" -F 'files=@index.html' -F 'files=@app.js;filename=js/app.js' \
  https://drop.example.com/api/v1/artifacts

# nová verze na stejném odkazu
curl -X PUT -H "Authorization: Bearer $DROP_TOKEN" -F 'files=@index.html' https://drop.example.com/api/v1/artifacts/<id>

# změna viditelnosti / názvu / platnosti
curl -X PATCH -H "Authorization: Bearer $DROP_TOKEN" -H 'Content-Type: application/json' \
  -d '{"visibility":"public"}' https://drop.example.com/api/v1/artifacts/<id>
```

| metoda | cesta | |
|---|---|---|
| `POST` | `/api/v1/artifacts` | nový artefakt: multipart `files`, nebo tělo `application/zip`, `application/gzip` (tar.gz), `application/x-tar` |
| `PUT`/`POST` | `/api/v1/put/{jméno}` | nový artefakt z jednoho souboru v těle |
| `GET` | `/api/v1/artifacts` | moje artefakty (`?q=` hledání, `?all=true` pro správce) |
| `GET` | `/api/v1/artifacts/{id}` | detail, soubory, verze |
| `PUT` | `/api/v1/artifacts/{id}` | nová verze (stejné formáty jako POST) |
| `PATCH` | `/api/v1/artifacts/{id}` | `title`, `visibility`, `entry`, `kind`, `expires` |
| `DELETE` | `/api/v1/artifacts/{id}` | smazání |
| `GET` | `/api/v1/me` | kdo jsem |
| `GET`/`POST`/`DELETE` | `/api/v1/tokens` | správa tokenů (jen z webu, ne tokenem) |

Volby při nahrání (query nebo pole formuláře): `title`, `visibility` (`private`/`users`/`public`),
`kind` (`site`/`files`/`auto`), `entry` (vstupní soubor), `expires` (`24h`, `7d`, `never`),
`unpack=1` (nahraný .zip/.tar.gz v multipartu rozbalit).

Druh se pozná sám: `index.html` v kořeni nebo jediný HTML soubor je web, jinak jde o soubory.
Kořen u souborů ukáže seznam, u jediného souboru na něj přesměruje. Společná kořenová složka
(`dist/…`) se z cest odstraní.

## Příkaz `drop`

[`tools/drop`](tools/drop) je tenký klient nad API (bash, `curl`, `tar`, `python3`):

```bash
drop report.pdf                      # → https://drop.example.com/v/<id>
drop ./dist --name "Dashboard" --public
drop ./dist --update <id>            # nová verze, odkaz zůstane
drop ls · drop info <id> · drop set <id> --private · drop rm <id>
```

Nastavení: `DROP_SERVER`, token v `DROP_TOKEN` nebo v souboru `~/.config/drop/token`.

## Vývoj

```bash
dotnet test
DROP_DEV_AUTH=true DROP_APP_URL=http://localhost:5000 ASPNETCORE_URLS=http://localhost:5000 dotnet run --project src/Drop
# režim subdomén lokálně (Chrome/Firefox překládají *.localhost na loopback):
DROP_DEV_AUTH=true DROP_APP_URL=http://localhost:5000 DROP_CONTENT_DOMAIN=content.localhost ASPNETCORE_URLS=http://localhost:5000 dotnet run --project src/Drop
```

## Nasazení

Image `ghcr.io/davidindra/drop` staví GitHub Actions (`edge` z `main`, semver z tagů `v*`).
Příklad v [`deploy/`](deploy/): `compose.yml` a `drop.env.example`. Reverzní proxy musí
směrovat aplikaci i `*.<obsahová doména>` na kontejner (port 8080), předat hlavičku `Host`
beze změny a nastavit `X-Forwarded-Proto`; limit velikosti těla aspoň `DROP_MAX_UPLOAD`
(v nginx `client_max_body_size`). Data jsou v `/data`, tedy databáze, soubory a klíče
k podpisu cookies. Zálohovat se mají celá.
