# Playback

- **Controller:** `PlaybackController` — `MyHub.VideoHosting.API/Controllers/PlaybackController.cs:24`
- **Route prefix:** `[Route("[controller]")]` → `/Playback` (`PlaybackController.cs:23`)
- **Class-level attributes:** `[ApiController]` (`PlaybackController.cs:22`), `[Route("[controller]")]`. No class-level `[Authorize]`, no `[RestrictOrigin]`.

This controller mints the only 2D/VR in-browser playback URL. Everything a player needs after that — the master playlist, variant playlists and `.ts` segments — is served by the separate `media-delivery` Cloudflare Worker (`workers/media-delivery/src/index.ts`), not by the API.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/Playback/{videoId}` | anonymous-reachable; access decided per request by `ContentAccessResolver` | Return a signed, time-limited HLS master-playlist URL |

Conventions (see the shared brief): JSON is System.Text.Json web defaults (camelCase), `AddControllers()` at `MyHub.VideoHosting.API/Program.cs:500`. Because the controller has `[ApiController]`, an argument-less `NotFound()` / `Unauthorized()` / `StatusCode(4xx)` produces an RFC 7807 **ProblemDetails** body (`application/problem+json`, `{type,title,status,traceId}`), while `NotFound("text")` returns a **plain string** (text/plain under default content negotiation; a JSON string literal if the client sends `Accept: application/json` only).

---

### `GET /Playback/{videoId}`
- **Source:** `MyHub.VideoHosting.API/Controllers/PlaybackController.cs:46`
- **Auth:** `[AllowAnonymous]` (`PlaybackController.cs:45`). The action itself authenticates the **JwtBearer** scheme explicitly (`HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme)`, `PlaybackController.cs:54`) to get the caller's user id (`ClaimTypes.NameIdentifier`, `PlaybackController.cs:55`). The JWT is read from the `stac` cookie when present (`Program.cs:462-468`); when there is no `stac` cookie the JwtBearer handler falls back to its framework default and reads an `Authorization: Bearer <jwt>` header (the custom `OnMessageReceived` only overrides the token when the cookie exists). The Identity application cookie is **not** consulted — a caller authenticated only by that cookie is treated as anonymous here.
- **Route params:**

| name | type | required | notes |
|---|---|---|---|
| videoId | Guid (`{videoId:guid}` constraint) | yes | The **VideoMetadata id** (the id from `/Blobs/films`, `/Films/featured`, etc.), not the processing-job id. A non-GUID segment does not match the route → 404 with empty body. |

- **Query params / Body:** none.

#### Processing order (exact)
1. Load `VideosMetadata` row by id (`PlaybackController.cs:48`). Missing → **404** (ProblemDetails) (`:49`).
2. `HlsMasterPlaylistPath` empty → **404** plain string `Video is not available for HLS playback (no completed transcode).` (`:50-51`).
3. Authenticate JwtBearer, take `NameIdentifier` (`:54-55`). Invalid/expired JWT → user id is null (no error by itself).
4. `IContentAccessResolver.CanAccessVideoAsync(userId, videoId, meta.IsPublic, meta.IncludedInSubscription, meta.FreeForRegistered)` (`:57`) — see decision order below.
5. If denied (`:57-74`):
   - user id is null (no token, or an expired/invalid one — whether sent as `stac` cookie or `Authorization: Bearer`) → **401** (ProblemDetails) with `WWW-Authenticate` (`:66-72`, RFC 6750 §3). Meaning: "authenticate (refresh) and retry". The header is `Bearer error="invalid_token"` when a `stac` cookie or `Authorization: Bearer` header was sent (`PresentedBearerCredential`, `:91-96`), else a bare `Bearer`. The resolver denies an unidentified caller only for gated content, and gated content is always reachable by some authenticated tier (admin at least), so a 401 never means "nobody can watch this".
   - authenticated user without access → **403** (ProblemDetails, via `StatusCode(403)`), no `WWW-Authenticate` (`:73`). Meaning: not entitled — show the subscribe/buy gate.
6. Resolve the provider **always for `VideoFormat.TwoD`**, also for VR films (`:80`; comment `:76-79`).
7. Master key = `VideoStorageKeys.MasterPlaylistKey(meta.JobId, meta.HlsMasterPlaylistPath)` (`:83`) → `videos/{JobId}/master.m3u8` when `JobId` is set, else the legacy stored path (`MyHub.VideoHosting.Contracts/Infrastructure/Storage/VideoStorageKeys.cs:18-23`).
8. `provider.CreatePlaybackUrl(masterKey)` (`:84`) and return `200 { url, expiresAt }` (`:85`).

#### Access decision — `ContentAccessResolver.CanAccessVideoAsync`
Source: `MyHub.VideoHosting.Services/ContentAccessResolver.cs:30-54` (registered scoped at `Program.cs:236`). First match wins:

| # | Rule | Grants to | Source |
|---|---|---|---|
| 1 | `isPublic` (access state "Free") | anyone, incl. anonymous | `ContentAccessResolver.cs:33` |
| 2 | video is an /about promo (EXISTS row in `AboutPromoVideos`) | anyone, incl. anonymous | `:37`; `MyHub.VideoHosting.DAL/Repositories/AboutPromoRepository.cs:22-23` |
| 3 | caller has no user id | → **deny** | `:39` |
| 4 | `freeForRegistered` | any identified caller | `:43` |
| 5 | user holds the admin role in the DB (`AspNetUserRoles` join, `NormalizedName == "ADMIN"` or name `admin`, case-insensitive user id) | admins | `:45`; `MyHub.VideoHosting.DAL/Repositories/UsersRepository.cs:168-176` |
| 6 | `includedInSubscription` **and** user has an active subscription: both dates non-sentinel (≥ 2000-01-01) and `start < now < end` | subscribers | `:49`; `UsersRepository.cs:157-163`; `MyHub.VideoHosting.DTOs/SubscriptionPolicy.cs:17,26-27` |
| 7 | an entitlement: per-video (`TargetType=Video`, `TargetId=videoId`) **or**, only if the video has a non-null `CollectionId`, per-collection; in both cases `WithdrawnAtUtc == null` and `AccessFromUtc != null && AccessFromUtc <= now` (cooling-off) | buyers | `:53`; `MyHub.VideoHosting.DAL/Repositories/EntitlementRepository.cs:44-83` |
| — | otherwise | deny | `:53` |

Notes: admin is decided from the DB, **not** from the JWT role claim (`ContentAccessResolver.cs:8-16`). There is no age-gate, region, or device rule in this decision.

- **Response 200:** anonymous object (no named DTO), `PlaybackController.cs:85`; `PlaybackUrl` record comes from `MyHub.VideoHosting.Infrastructure/Storage/R2PlaybackUrlProvider.cs:48`.

| field | type | nullable | notes |
|---|---|---|---|
| url | string | no | `{Storage:R2:PublicBaseUrl}/videos/{jobId}/master.m3u8?token={token}&exp={exp}` (see Signed URL format) |
| expiresAt | string (DateTimeOffset, ISO 8601 with offset) | no | `UtcNow + TTL`; equals `exp` in unix seconds |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | access granted | `{ url, expiresAt }` |
| 401 | gated video and no valid JWT (missing, expired or invalid; cookie or header) (`:66-72`) | ProblemDetails; header `WWW-Authenticate: Bearer` or `Bearer error="invalid_token"` |
| 403 | authenticated but not entitled (`:73`) | ProblemDetails |
| 404 | no such video (`:49`) | ProblemDetails |
| 404 | video has no `HlsMasterPlaylistPath` (`:50-51`) | plain string |
| 404 | `{videoId}` not a GUID (route constraint) | empty |
| 500 | `Storage:R2:PublicBaseUrl` or `Storage:R2:PlaybackSigningSecret` not configured (`R2PlaybackUrlProvider.cs:33-36`, `InvalidOperationException`), or no TwoD provider registered (`PlaybackUrlProviderResolver.cs:20`) | Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`) |

- **Caching:** None set in code on the API response. (The Worker sets its own headers on media objects; see below.)

#### Signed URL format
Source: `MyHub.VideoHosting.Infrastructure/Storage/R2PlaybackUrlProvider.cs:31-66`, options `MyHub.VideoHosting.Infrastructure/Storage/R2Options.cs`.

- **Host:** `Storage:R2:PublicBaseUrl` (trailing `/` trimmed, `:46`) — the hostname bound to the media-delivery Worker. `wrangler.toml` comments name `media.myhub.com.pl` (prod, dashboard-bound) and `media-dev.myhub.com.pl` (dev, `workers/media-delivery/wrangler.toml:37`).
- **Path:** the bucket key with leading `/` trimmed (`:38`) → `/videos/{jobId}/master.m3u8`.
- **Query:** `token={token}&exp={exp}` (`:47`).
- **exp:** unix seconds of `UtcNow + TTL` (`:42-43`). TTL = `Storage:R2:PlaybackTokenTtlMinutes` (`R2Options.cs:40`, default 240); any value ≤ 0 also falls back to 240 (`R2PlaybackUrlProvider.cs:41`). Options are bound once at startup (`Program.cs:323-324`).
- **token:** `base64url( HMAC-SHA256( key = UTF-8(Storage:R2:PlaybackSigningSecret), msg = UTF-8("{id}:{exp}") ) )`, no padding, `+`→`-`, `/`→`_` (`:44, 61-66`). `{id}` is the path segment after `videos/` — i.e. the **job id** (`ExtractVideosId`, `:52-59`).
- **Scope of a token:** it authorizes every object under `videos/{id}/` until `exp`. It is **not** bound to a user, IP, session or video-metadata id — anyone holding the URL can play until expiry.
- **Worker verification** (`workers/media-delivery/src/index.ts:104-112, 198-204`): requires ≥3 path segments starting `videos/`; recomputes the HMAC with the Worker secret `MEDIA_SIGNING_SECRET` (must equal the API secret; `wrangler.toml:14-16`); rejects if `exp*1000 < now` or mismatch → `403` text `Forbidden`. Constant-time compare (`:218-223`).

#### Master vs. variant/segment URLs, and rewriting
- Only the **master playlist** URL is minted by the API. Variant playlists and segments are **not** separately signed; they reuse the same `token`+`exp`.
- The Worker **rewrites every `.m3u8`** it serves after verification (`index.ts:121-138`, `rewritePlaylist` `:173-196`): each relative resource line, and each `URI="..."` attribute in tag lines (`#EXT-X-MAP`/`#EXT-X-KEY`/`#EXT-X-MEDIA`), gets `?token=…&exp=…` appended (or `&…` if it already has a query). Absolute (`scheme://`), protocol-relative (`//`), `data:` URIs and URIs already containing `token=` are left untouched (`:179-180`). It never mints a new token.
- Rewritten playlists: `Content-Type: application/vnd.apple.mpegurl`, `Cache-Control: no-store`, always full 200 (Range ignored) (`:125-137`).
- Segments/other objects: original bytes, HTTP Range supported (206 + `Content-Range`), `Cache-Control: private, max-age=31536000, immutable` for `.ts`, `private, max-age=60` otherwise (`:141-164, 248-253`).
- Methods: `GET`, `HEAD`, `OPTIONS` (204); anything else 405 (`:38-40`).
- **CORS:** a single origin from the Worker var `ALLOWED_ORIGIN` (`index.ts:30-36`; `wrangler.toml:12` prod `https://myhub.com.pl`, `:46` dev `https://dev.myhub.com.pl`; `*` only if unset). Allowed request header: `Range` only. **A client app on another origin will be blocked by browser CORS for XHR/fetch-based players (hls.js) until `ALLOWED_ORIGIN` is changed or widened.** Native HLS in Safari `<video src>` is not subject to this for media loads.
- Thumbnails are a separate, **ungated** branch: `GET {PublicBaseUrl}/thumbnails/{guid}.{jpg|jpeg|png|webp}` only (`index.ts:56-102`), `Cache-Control: public, max-age=300, s-maxage=604800, stale-while-revalidate=86400`.

#### Rendition ladder (not exposed by any endpoint)
The API response contains only the master URL; the ladder is discovered by the player from `master.m3u8`. The available qualities are stored in `VideoMetadata.AvailableQualities` (JSON, `MyHub.VideoHosting.DAL/DAOs/VideoMetadata.cs:82`, written at `MyHub.VideoHosting.API/BackgroundJobs/VideoProcessingJob.cs:170`) but **no DTO exposes it**.

Transcoder: `MyHub.VideoHosting.Infrastructure/Video/HlsLadderTranscoder.cs`. libx264 `-preset veryfast -profile:v high`, GOP 48 (`:164`), `yuv420p` (`:152`), AAC 128k stereo when the source has audio (`:166`), HLS VOD, 6 s segments, `mpegts`, `independent_segments` (`:171`); files `master.m3u8`, `v{i}/index.m3u8`, `v{i}/seg_%03d.ts` (`:172-174`). Rungs above the source height are dropped; a source shorter than 360 gets only the 360 rung (`:63-69`). Quality labels are `{height}p` → `v{i}/index.m3u8` (`:119-120`).

| height | 2D avg / max / buf (kbps) `:25-33` | VR avg / max / buf (kbps) `:43-51` |
|---|---|---|
| 360 | 600 / 800 / 1200 | 900 / 1050 / 1500 |
| 480 | 1400 / 1600 / 2100 | 2000 / 2300 / 3000 |
| 720 | 2800 / 3200 / 4200 | 4000 / 4600 / 6000 |
| 1080 | 5000 / 5500 / 7500 | 8000 / 9000 / 12000 |
| 1440 | 8000 / 8800 / 12000 | 14000 / 15600 / 21000 |
| 2160 | 14000 / 15400 / 21000 | 28000 / 31000 / 42000 |

Width is `-2` (aspect preserved) (`:152`).

- **Example:**

```http
GET /Playback/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
{
  "url": "https://media.example.com/videos/9b8a7c6d-1e2f-4a3b-8c9d-0e1f2a3b4c5d/master.m3u8?token=q3Xr0Yb1c2d3e4f5g6h7i8j9k0lMnOpQrStUvWxYz_A&exp=1792760400",
  "expiresAt": "2026-10-23T14:20:00.1234567+00:00"
}
```

Player follow-up (all served by the Worker): `GET https://media.example.com/videos/9b8a…/master.m3u8?token=…&exp=…` → body lines such as `v2/index.m3u8?token=…&exp=…`; then `v2/seg_000.ts?token=…&exp=…`.

#### Notes / quirks
- **401 vs 403 depends only on whether the caller is authenticated** (KAN-153). Previously the 401 branch required a `stac` cookie (`Request.Cookies.ContainsKey("stac")`), so after the cookie expired with the JWT, or for an expired `Authorization: Bearer` header, the caller got 403. Test matrix: `MyHub.VideoHosting.Tests/PlaybackAuthStatusTests.cs`.
- `GET /api/videos/{filmId}/deovr-launch` still has the old cookie-name rule (`DeoVRController.cs:63-65`).
- `expiresAt` is the token expiry; a long viewing session that outlives it will start getting 403 from the Worker on later segments. Re-call this endpoint to get a fresh URL (the job-id path is stable).
- VR films get the same URL; for headset playback see `DeoVR.md`.
- The resolver gets the video flags from the row read in step 1; the promo/admin/subscription/entitlement lookups are live DB queries per request.
