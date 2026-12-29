# media-delivery Worker

Cloudflare Worker that fronts the **private** R2 bucket `myhub-2d-videos-mvp-sfw` and streams
token-protected 2D HLS to subscribed viewers. It is purely an implementation detail of the R2
playback path — the MyHub API and frontend depend on `IPlaybackUrlProvider`, never on this Worker
directly, so the storage/CDN provider can be swapped without touching them.

## Shared-secret contract (keep both sides in sync)

The API (`R2PlaybackUrlProvider`) and this Worker MUST agree on:

```
token = base64url( HMAC_SHA256( SECRET, "{id}:{exp}" ) )
  {id}  = the path segment after "videos/"  (authorizes every object under videos/{id}/)
  {exp} = token expiry, unix seconds
URL   = https://{media-host}/videos/{id}/master.m3u8?token={token}&exp={exp}
```

- `SECRET` = the API user-secret `Storage:R2:PlaybackSigningSecret` == the Worker secret `MEDIA_SIGNING_SECRET`.
- The player appends the **same** `token`+`exp` to every sub-request (variant playlists + segments).
- The Worker recomputes the HMAC from the `{id}` in the request path; mismatched/expired tokens → `403`.
- Tokens whose `exp` lies more than `MAX_TTL_SECONDS` (+300 s clock skew) in the future → `403`, even
  with a valid HMAC. Default `14400` (= the API default `Storage:R2:PlaybackTokenTtlMinutes` of 240).
  If you raise the API TTL, raise `MAX_TTL_SECONDS` in `wrangler.toml` too, or new URLs will be rejected.
- CORS: `Access-Control-Allow-Origin` is only ever `ALLOWED_ORIGIN`. If that var is unset, the Worker
  sends **no** CORS headers (fail closed, no `*` fallback) and logs a warning.
- Only objects under `videos/{id}/...` are served; anything else → `404`.

## Deploy

Prereqs: a Cloudflare account with the R2 bucket, and `npm install` here (installs wrangler).

```bash
cd workers/media-delivery
npm install
wrangler login
# set the signing secret (MUST equal the API's Storage:R2:PlaybackSigningSecret):
wrangler secret put MEDIA_SIGNING_SECRET
wrangler deploy
```

Then bind a media hostname (e.g. `media.myhub.com.pl`) to the Worker via **Cloudflare dashboard →
Workers → this Worker → Settings → Domains & Routes → Custom Domain**, or a `routes` entry in
`wrangler.toml`. Finally set the API user-secret `Storage:R2:PublicBaseUrl = https://media.myhub.com.pl`.

## Dev environment

A second worker `media-delivery-dev` is defined via a Wrangler environment (`[env.dev]` in
`wrangler.toml`) — same code as prod, only the env config differs: it binds the dev R2 bucket
`your-dev-bucket` and serves on `media-dev.myhub.com.pl` with CORS origin `https://dev.myhub.com.pl`.
The prod (top-level) config is deployed with a bare `wrangler deploy`; dev is deployed with
`--env dev`.

```bash
cd workers/media-delivery
wrangler deploy --env dev
# dev signing secret (its OWN value; must equal the DEV API's Storage:R2:PlaybackSigningSecret):
wrangler secret put MEDIA_SIGNING_SECRET --env dev
```

Prereqs (human gates): the dev R2 bucket `your-dev-bucket` must already exist, and `media-dev.myhub.com.pl`
DNS must resolve to the account before the Custom Domain will provision.

## Local test

Unit tests (no extra dependencies — Node's built-in test runner with TypeScript type-stripping,
Node >= 22.18; R2 is mocked in-memory):

```bash
cd workers/media-delivery
npm test
```


`wrangler dev` runs it locally with a local R2 simulation; for a real check, deploy and request a
`master.m3u8?token=…&exp=…` issued by `GET /Playback/{videoId}` on the API.
