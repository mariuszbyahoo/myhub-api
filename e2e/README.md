# Local auth/access E2E

Local Playwright harness that drives the **real OAuth2 PKCE flow** against a locally-run API to
verify authorization behaviour (used where the prod-targeting `ClientApp/e2e` harness can't reach
unpushed code). Reusable fixture: `local-fixture.sql`.

## One-time setup
```bash
npm install                 # installs Playwright (browsers are shared from any prior install)
```

## Run the API locally (new code) with a JWT secret
```bash
# from the backend repo root
JWTSecretKey="<random-string-of-at-least-32-utf8-bytes>" ASPNETCORE_ENVIRONMENT=Development \
  ADMIN_PASSWORD="<local-admin-password>" \
  ConnectionStrings__DefaultConnection="Host=localhost;Port=5432;Database=CreativeCookies;Username=<user>;Password=<password>" \
  ASPNETCORE_URLS="https://localhost:7034;http://localhost:5201" \
  dotnet run --project MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj --no-launch-profile
```
The key is validated at startup: missing or shorter than 32 UTF-8 bytes (what HS256 requires) and the
app refuses to start with an explicit message instead of failing on the first login.

### Settings `/Playback` needs locally
`/Playback` mints a media-Worker URL, so besides the above the API needs (key names only — values go in
user-secrets or env vars, never in the repo; env-var form uses `__`, e.g. `Storage__R2__PublicBaseUrl`):

| Key | Needed for | Notes |
| --- | --- | --- |
| `Storage:R2:PublicBaseUrl` | `/Playback` → 200 | Any absolute URL locally (the media Worker host); missing → 500. |
| `Storage:R2:PlaybackSigningSecret` | `/Playback` → 200 | Any non-empty string locally (HMAC key shared with the Worker); missing → 500. Also read by DeoVR. |
| `Storage:R2:AccountId` | uploads / transcode / `/health` R2 probe | May be blank locally: the API starts, logs a Warning and storage calls fail with an error naming the key. **Production refuses to start** when it is blank. |
| `Storage:R2:AccessKeyId`, `Storage:R2:SecretAccessKey`, `Storage:R2:BucketName` | uploads / transcode / `/health` R2 probe | Not needed for these E2E scripts. |

The E2E checks only assert the issued URL; they never fetch HLS bytes, so dummy values are fine.

The app migrates + seeds roles and the admin (`AdminEmail` / `ADMIN_PASSWORD`). Without `ADMIN_PASSWORD`
on a fresh DB the admin gets a random, unlogged password and the fixture users below are not
login-able — set it before the first run. Export the same `ADMIN_PASSWORD` when running the E2E scripts.

## Seed the fixture (after the API has run once)
```bash
docker exec -i sfw-postgres psql -U postgres -d CreativeCookies < local-fixture.sql
```
Seeds: OAuth client (`Id` == config `ClientId`, redirect `https://localhost:7034/e2e-callback`), a
**subscriber** `subscriber.e2e@myhub.local` / `ADMIN_PASSWORD` (open subscription window → role `subscriber`
at token issue), two Premium HLS-playable videos (A1 owned, A2 unowned), and a non-subscriber
**buyer** `buyer.e2e@myhub.local` with an immediate (`AccessFromUtc = now()`) entitlement to A1.
Re-applying the fixture is safe and repairs an entitlement seeded with a NULL `AccessFromUtc` by an
older version of it.

## Step 1 — auth-scheme unification
```bash
JWT_SECRET="<same as the API's JWTSecretKey>" npm run step1
```
**Login (`login.mjs`, shared by every script here).** The scripts sign in exactly as the SPA does: the
unauthenticated `/auth/authorize` redirects to the SPA login with a `login_challenge`, `POST /account/login`
(`Origin` + `X-CSRF: 1` + a JSON body) sends it back, and the returned `next` (the rebuilt `/auth/authorize` URL)
yields the code. The SPA itself does not have to run. The `Origin` must be in the API's CSRF allowlist: `SPA_ORIGIN`
(default `https://localhost:44495`, which Development always allows; otherwise an origin listed in `ClientUrl`).

Checks: 8.
Asserts: subscriber PKCE login → authorization code → token; JWT role is `subscriber` (not admin);
`/Playback` **200** under the unified JWT scheme, returning a signed `master.m3u8` URL with a future
expiry (this replaces the old `/SAS/film` check — that endpoint no longer exists); an **expired** token
sent as the `stac` cookie → **401** (stricter lifetime validation). Real HLS byte-streaming is out of
scope (downstream of auth; unaffected by the swap).

## Step 8 — per-video entitlement (5 checks)
```bash
npm run step8
```
Asserts: buyer login; JWT role is `nonsubscriber`; owned video `/Playback` **200** (entitlement);
unowned video **403**; `/Entitlements/mine` lists the owned video.

## Staging/dev smoke: SMTP sink and 2FA account (KAN-228)

The Playwright smoke (login, login + TOTP, recovery code, forgot → reset, logout) needs two things on the
target stack: a sink that captures outgoing mail, and an account with a known TOTP secret. Never set up either
one on production.

### Where the sink runs
The sink is [smtp4dev](https://github.com/rnwood/smtp4dev). It accepts any credentials, delivers nothing and keeps
the last 100 mails in memory. The API requires STARTTLS with a valid certificate, so a one-shot container creates a
self-signed one and the API trusts it through `SSL_CERT_FILE`, in addition to the system CAs.

| Stack | Sink |
| --- | --- |
| Staging tenant (`deploy/staging/`) | Always started as `<name>-smtp`. The API uses it when `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER` and `SMTP_PASSWORD` are **all blank or absent** in `<name>.env`. A tenant that must deliver real mail sets all four. |
| MyHub dev (`deploy/docker-compose.smtp-sink.yml`) | Opt-in, see below. |
| A co-hosted live instance | None. That stack is the live site and its users need real confirmation mails. |
| Production | None. `deploy/docker-compose.yml` is shared with dev, so the sink is not in it. |

To enable it on the **MyHub dev box**, add this to `deploy/.env` there. Keep `docker-compose.override.yml` in the
list only if the file exists: setting `COMPOSE_FILE` turns off its automatic loading.
```bash
COMPOSE_FILE=docker-compose.yml:docker-compose.override.yml:docker-compose.smtp-sink.yml
```
Then start the sink and roll the API, with `IMAGE_TAG` set to the running API's tag:
```bash
docker compose --env-file .env up -d smtp-sink
IMAGE_TAG=<running api sha> docker compose --env-file .env up -d --no-deps api
```
From then on **no mail from MyHub dev reaches a real inbox**. To undo it, remove the `COMPOSE_FILE` line and roll the API again.

### Seed the 2FA account
`seed-2fa-user.mjs` prints SQL and has no dependencies. It reads these variables; store them as secrets of the CI
environment that runs the smoke, never in the repo:

| Variable | Value |
| --- | --- |
| `E2E_2FA_EMAIL` | Address used only by this account. The sink captures its mail, so it need not exist. |
| `E2E_2FA_PASSWORD` | At least 12 characters, and it must meet the API's password policy if the smoke sets it again through reset. |
| `E2E_2FA_TOTP_SECRET` | Base32 (`A-Z2-7`), 32 characters: `LC_ALL=C tr -dc 'A-Z2-7' </dev/urandom \| head -c 32` |
| `E2E_2FA_RECOVERY_CODES` | Comma-separated, at least 8 characters each (letters, digits, dashes), e.g. five from `openssl rand -hex 5` |

Run it after the API has started once, from any machine with Node and SSH access to the box:
```bash
set -o pipefail   # without it, a seed script error looks like success
node seed-2fa-user.mjs | ssh <box> docker exec -i <db-container> psql -v ON_ERROR_STOP=1 -U <db-user> -d <db-name>
```
The last line must be `COMMIT`. The script refuses an email that belongs to another account. **Run it before every
smoke run**: recovery codes are single use and the reset scenario changes the password; seeding restores both and
clears a lockout.

### Reading mail from the SMTP sink
The sink's UI and API have no login and the mails contain live password-reset links, so they listen on the box's
loopback only. Do not route them through Traefik. Open a tunnel and point `SMTP_SINK_URL` at it:
```bash
ssh <box> docker port <name>-smtp 80     # staging: random port unless SMTP_SINK_API_PORT is set in <name>.env
ssh -N -L 5080:127.0.0.1:<port> <box>    # MyHub dev: port 5080 unless SMTP_SINK_API_PORT is set
export SMTP_SINK_URL=http://127.0.0.1:5080
```
- `GET /api/Messages?searchTerms=<recipient>&pageSize=50` returns `results[]` with `id`, `to[]`, `subject`, `receivedDate`.
- `GET /api/Messages/<id>/html` returns the body. The API's mails are HTML only, so `/plaintext` answers 404.

`forgot-password` answers before the mail is sent, so poll. Filter by recipient and by time, or a link from an
earlier run can match:
```js
async function waitForMail(to, since, timeoutMs = 30_000) {
  const sink = process.env.SMTP_SINK_URL;
  for (const deadline = Date.now() + timeoutMs; Date.now() < deadline; await new Promise((r) => setTimeout(r, 1000))) {
    const list = await (await fetch(`${sink}/api/Messages?searchTerms=${encodeURIComponent(to)}&pageSize=50`)).json();
    const mail = list.results
      .filter((m) => m.to.includes(to) && new Date(m.receivedDate) >= since)
      .sort((a, b) => new Date(b.receivedDate) - new Date(a.receivedDate))[0];
    if (mail) return (await fetch(`${sink}/api/Messages/${mail.id}/html`)).text();
  }
  throw new Error(`no mail for ${to} within ${timeoutMs} ms`);
}

const since = new Date();   // before submitting the forgot-password form
// ... submit the form ...
const html = await waitForMail(process.env.E2E_2FA_EMAIL, since);
const link = html.match(/href='([^']+)'/)[1].replaceAll('&amp;', '&');
```
`since` is compared with the box's clock, so both machines need NTP.
