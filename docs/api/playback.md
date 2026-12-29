# Playback: getting a playable HLS URL

Short version:
1. Call `GET /Playback/{videoId}` with the user's access token (the `stac` cookie or `Authorization: Bearer`).
2. You get a short-lived signed URL to `master.m3u8` on the media-delivery Worker.
3. Hand that URL to an HLS player (hls.js, or native HLS on Safari).

Endpoint-level detail is in [endpoints/Playback.md](endpoints/Playback.md) and, for VR headsets, [endpoints/DeoVR.md](endpoints/DeoVR.md).

---

## 1. Mint endpoint: `GET /Playback/{videoId:guid}`

| | |
|---|---|
| Source | `MyHub.VideoHosting.API/Controllers/PlaybackController.cs:39-78`. The class has `[ApiController]` and `[Route("[controller]")]` (`:22-23`). |
| Route param | `videoId` (Guid) is the **VideoMetadata id**, i.e. the `id` of a film tile from `GET /Blobs/films`. Not the transcode job id. |
| Query / body | None. |
| Auth | `[AllowAnonymous]` (`:45`). The action runs the JwtBearer handler itself (`:54-55`). The token comes from the `stac` cookie, or from `Authorization: Bearer` when no `stac` cookie is sent (`Program.cs:462-470`). **The Identity application cookie is ignored** here. |
| Caching | None set in code on the API response. |

**Response 200** (`:77`), an anonymous object:

| Field | Type | Nullable | Notes |
|---|---|---|---|
| `url` | string | no | Signed master playlist URL (§3). |
| `expiresAt` | string (ISO-8601 DateTimeOffset) | no | When the signature stops being accepted (UTC). |

```http
GET /Playback/3f2b7c1e-9a4d-4e0b-8c1a-2d5e6f7a8b9c HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
{
  "url": "https://media.example.com/videos/7d1e2f3a-0b4c-4d5e-8f6a-1b2c3d4e5f60/master.m3u8?token=q3Jm0Yt8...&exp=1792765200",
  "expiresAt": "2026-10-23T18:20:00+00:00"
}
```

## 2. Decision order

### 2.1 The controller (`PlaybackController.cs:48-85`)

| Step | Condition | Result |
|---|---|---|
| 1 | No `VideosMetadata` row for `videoId` | **404**, ProblemDetails body (`NotFound()` under `[ApiController]`) (`:49`) |
| 2 | `HlsMasterPlaylistPath` empty (not transcoded yet, or failed) | **404**, plain-string body `Video is not available for HLS playback (no completed transcode).` (`:50-51`) |
| 3 | Authenticate the JwtBearer token; take `nameid` as `userId`, or null (`:54-55`) | n/a |
| 4 | `ContentAccessResolver.CanAccessVideoAsync(...)` returns false **and** there is no valid token (`userId` null: no credential, or an expired/invalid one) | **401**, ProblemDetails, `WWW-Authenticate: Bearer` (no credential sent) or `WWW-Authenticate: Bearer error="invalid_token"` (a `stac` cookie or `Authorization: Bearer` header was sent but did not authenticate) (`:66-72`, RFC 6750 §3) |
| 5 | Resolver returns false for an authenticated user | **403**, ProblemDetails (`StatusCode(403)`), no `WWW-Authenticate` (`:73`) |
| 6 | Allowed | Sign `videos/{JobId}/master.m3u8`, falling back to the legacy stored path when `JobId` is null (`VideoStorageKeys.MasterPlaylistKey`, `:83`). Always uses the R2 provider, VR included (`:80`). **200**. |
| – | Non-Guid `videoId` | **404**, empty body (route constraint) |
| – | `Storage:R2:PublicBaseUrl` or `Storage:R2:PlaybackSigningSecret` missing | **500**. `InvalidOperationException` (`R2PlaybackUrlProvider.cs:33-36`), answered in Production with a ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`). |

### 2.2 `ContentAccessResolver.CanAccessVideoAsync`

Source: `MyHub.VideoHosting.Services/ContentAccessResolver.cs:30-54`. Checked top to bottom; the first match wins:

1. `isPublic` → **allow**, including anonymous (`:33`).
2. The video is an /about promo, i.e. an `AboutPromoVideos` row exists → **allow**, including anonymous (`:37`).
3. No `userId` → **deny** (`:39`).
4. `freeForRegistered` → **allow** for any identified user (`:43`).
5. The user is an admin, read **from the DB role tables** rather than the JWT claim → **allow** (`:45`; `UsersRepository.IsUserAdmin`).
6. `includedInSubscription` and the user has an active subscription → **allow** (`:49`).
   - Active means `start < now < end`, with both dates at or after 2000-01-01 (`UsersRepository.IsUserSubscriber`).
7. Otherwise: **allow** if there is a per-video or per-collection entitlement, else **deny** (`:53`; `EntitlementRepository.HasVideoEntitlement`). An entitlement counts only when:
   - it is not withdrawn (`WithdrawnAtUtc == null`), and
   - `AccessFromUtc` is set and in the past. This implements the cooling-off delay.

There is no age, geo or device rule.

### 2.3 401 vs 403: what a client should do

- **401** means "authentication is the fix": the video is gated and the request has no valid token. That covers a missing token (anonymous, or the browser already dropped the expired `stac` cookie, whose `Expires` = JWT `exp` = 1 h) and an expired/invalid token sent as `stac` cookie or `Authorization: Bearer` header. Refresh (`POST /auth/token`, `grant_type=refresh_token`; see [auth.md](auth.md#33-how-refresh-works)) and retry once; if there is no session to refresh, show the login gate.
  - `WWW-Authenticate: Bearer error="invalid_token"` = a credential was sent and rejected; bare `WWW-Authenticate: Bearer` = no credential was sent (RFC 6750 §3.1).
- **403** means authenticated but not entitled. Show the subscribe or buy gate; refreshing will not help.
- Public and /about promo videos never answer 401 or 403: they play for anyone, even with an expired token.
- Before KAN-153 a 401 required the `stac` cookie to be present, so after the cookie expired the answer was 403. That workaround ("treat 403 for a logged-in user as refresh once") is no longer needed for `/Playback`.
- **Not yet aligned:** `GET /api/videos/{filmId}/deovr-launch` still uses the old cookie-name rule (`DeoVRController.cs:63-65`): 401 only when a `stac` cookie is sent, otherwise 403.

## 3. Signed URL format

Signer: `MyHub.VideoHosting.Infrastructure/Storage/R2PlaybackUrlProvider.cs:31-66`.

```
{Storage:R2:PublicBaseUrl}/videos/{jobId}/master.m3u8?token={token}&exp={exp}
```

| Part | Value | Source |
|---|---|---|
| `exp` | Unix seconds, now + TTL | `:41-43` |
| TTL | `Storage:R2:PlaybackTokenTtlMinutes`. Default **240 min**; ≤ 0 also means 240. | `R2Options.cs:40`, provider `:41` |
| `token` | `base64url-nopad( HMAC-SHA256( key = UTF8(Storage:R2:PlaybackSigningSecret), msg = UTF8("{jobId}:{exp}") ) )` | `:44`, `:61-66` |
| Scope | Everything under `videos/{jobId}/`. Not bound to a user, IP or session, so anyone holding the URL can play until `exp`. | `ExtractVideosId` `:52-59` |

Config keys: `Storage:R2:PublicBaseUrl` and `Storage:R2:PlaybackSigningSecret` (env `R2_PUBLIC_BASE_URL` and `R2_PLAYBACK_SIGNING_SECRET` in `deploy/.env.example`). The Worker-side secret binding is `MEDIA_SIGNING_SECRET`, and it must equal the API's. Values are never shown here.

### 3.1 The media-delivery Worker (`workers/media-delivery/src/index.ts`)

**Verification:**
- Recomputes the HMAC and rejects a missing, expired or mismatched token with **403 `Forbidden`** (plain text) (`:104-112`, `verify` `:198-204`, constant-time compare).
- Paths outside `videos/{id}/...` return 404.

**Playlist rewriting.** Only the master URL is signed by the API. The Worker rewrites every `.m3u8` it serves, appending the same `token`/`exp` to each relative child URI (`:114-138`, `rewritePlaylist`). Variant playlists and segments therefore work without further signing.

**Cache headers:**
- Playlists: `Cache-Control: no-store`.
- `.ts` segments: original bytes, with Range support, and long-lived private caching (see `index.ts` below `:140`).

**CORS:**
- `Access-Control-Allow-Origin` is the **single** value `ALLOWED_ORIGIN` (`:30`).
- `wrangler.toml:12` sets it to the production client origin and `:46` to the dev client origin.
- The only allowed request header is `Range`.
- **A client on a new origin must be added here, or hls.js XHR/fetch is blocked.** Supporting several origins needs a Worker change.

**Expiry:**
- When `exp` passes mid-playback, further segment requests get 403. The API issues no refresh token for media.
- A client must call `/Playback/{id}` again before `expiresAt` and swap the source (or reload at the current position). The current client does not; see [client-integration.md](client-integration.md).

**Thumbnails:** served **ungated** at `{PublicBaseUrl}/thumbnails/{guid}.{jpg|jpeg|png|webp}` (`index.ts:56-102`). The DTO field `thumbnailUrl` already contains the full URL.

## 4. Renditions / quality ladder

- **No API field exposes the available qualities.** `VideoMetadata.AvailableQualities` is written by the transcode job (`Services/.../VideoProcessingJob.cs:170`), but no DTO includes it.
- The player discovers renditions from `master.m3u8`.

Ladder settings (`Infrastructure/Video/HlsLadderTranscoder.cs`):
- H.264 (libx264 veryfast, high profile, GOP 48, yuv420p).
- AAC 128k stereo when the source has audio.
- 6 s MPEG-TS segments named `v{i}/index.m3u8` and `v{i}/seg_%03d.ts` (`:152-174`).
- Rungs above the source height are dropped; the 360p rung is always kept (`:63-69`).

| Height | 2D avg / max / buf kbps (`:25-33`) | VR avg / max / buf kbps (`:43-51`) |
|---|---|---|
| 360 | 600 / 800 / 1200 | 900 / 1050 / 1500 |
| 480 | 1400 / 1600 / 2100 | 2000 / 2300 / 3000 |
| 720 | 2800 / 3200 / 4200 | 4000 / 4600 / 6000 |
| 1080 | 5000 / 5500 / 7500 | 8000 / 9000 / 12000 |
| 1440 | 8000 / 8800 / 12000 | 14000 / 15600 / 21000 |
| 2160 | 14000 / 15400 / 21000 | 28000 / 31000 / 42000 |

## 5. VR (DeoVR)

Covered in [endpoints/DeoVR.md](endpoints/DeoVR.md).
- **`GET /api/videos/{filmId}/deovr-launch`** applies the same resolver, but still the **old** 401/403 rule (401 only when a `stac` cookie is sent; see §2.3). It returns:
  - `deovrJsonUrl`
  - `deeplinkUrl` (`deovr://…`)
  - `expiresAt`
- **`GET /api/videos/{filmId}/deovr-descriptor?token&expires`** is fetched by the DeoVR app. It checks an HMAC launch token (`DeoVR:LaunchTokenSecret`, falling back to the playback signing secret; default expiry 7200 s) and returns a descriptor containing freshly signed master URLs.

## 6. Checklist for a new client

- [ ] Send the access token: `credentials: 'include'` (cookie), or `Authorization: Bearer <access_token>`.
- [ ] Refresh proactively before 1 h; do not wait for a 401 from `/Playback` (§2.3).
- [ ] Add the client origin to the Worker's `ALLOWED_ORIGIN`, and to API CORS `ClientUrl` ([auth.md §5](auth.md#5-registering-a-second-oauth-client-new-client-app-on-another-domain)).
- [ ] Re-mint before `expiresAt`, and handle 403 from the media host by re-minting.
- [ ] Treat a plain-string 404 as "still processing", not as an error that logs the user out.
