# DeoVR

- **Controller:** `DeoVRController` — `MyHub.VideoHosting.API/Controllers/DeoVRController.cs:23`
- **Route prefix:** `[Route("api/videos")]` → `/api/videos` (`DeoVRController.cs:21`) — note the `api/` prefix, unlike most controllers.
- **Class-level attributes:** `[Route("api/videos")]`, `[ApiController]` (`:22`). No class-level `[Authorize]`, no `[RestrictOrigin]`.

Hand-off of a film to the DeoVR headset app. Step 1 (browser, user's session): get a launch URL. Step 2 (DeoVR app, no cookies): fetch a JSON descriptor using the launch token; the descriptor contains a signed HLS master URL identical in format to `/Playback` (see `Playback.md`).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/api/videos/{filmId}/deovr-launch` | anonymous-reachable; access decided by `ContentAccessResolver` | Mint a DeoVR descriptor URL + `deovr://` deeplink |
| GET | `/api/videos/{filmId}/deovr-descriptor?token=&expires=` | anonymous; gated by HMAC launch token | DeoVR JSON descriptor with signed HLS URL |

Conventions: see `Playback.md` header.

Configuration keys (names only): `DeoVR:PublicApiBaseUrl` (fallback `ApiUrl`) for building the descriptor URL (`DeoVRController.cs:43-45`); `DeoVR:LaunchTokenSecret` (fallback `Storage:R2:PlaybackSigningSecret`) and `DeoVR:LaunchTokenExpirySeconds` (default 7200) (`MyHub.VideoHosting.Services/DeoVRService.cs:49-52`); plus the `Storage:R2:*` playback keys.

---

### `GET /api/videos/{filmId}/deovr-launch`
- **Source:** `MyHub.VideoHosting.API/Controllers/DeoVRController.cs:51`
- **Auth:** `[AllowAnonymous]` (`:50`); the action authenticates JwtBearer explicitly (`:59-60`) and calls the same `IContentAccessResolver.CanAccessVideoAsync` as `/Playback` (`:62`). Decision order: see `Playback.md` → "Access decision".
- **Route params:** `filmId` Guid (`{filmId:guid}`) — VideoMetadata id.
- **Response 200:** `DeoVRLaunchDto` — `MyHub.VideoHosting.DTOs/DeoVR/DeoVRLaunchDto.cs:9` (positional record → camelCase properties)

| field | type | nullable | notes |
|---|---|---|---|
| deovrJsonUrl | string | no | `{publicApiBase}/api/videos/{filmId}/deovr-descriptor?token={token}&expires={unixSeconds}` (`:78`) |
| deeplinkUrl | string | no | `deovr://` + `deovrJsonUrl` (`:79`) |
| expiresAt | string (DateTimeOffset ISO 8601) | no | launch-token expiry (`UtcNow + DeoVR:LaunchTokenExpirySeconds`) |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | allowed and descriptor buildable | `DeoVRLaunchDto` |
| 401 | denied, no valid JWT, and a `stac` cookie is present (`:64-65`) | ProblemDetails |
| 403 | denied otherwise (`:66`) | ProblemDetails |
| 404 | film not found (`:54`) | ProblemDetails |
| 404 | no HLS master key (`:70-74`) | plain string `DeoVR playback not available for this film.` |
| 404 | `filmId` not a GUID | empty |
| 500 | neither `DeoVR:PublicApiBaseUrl` nor `ApiUrl` configured (constructor throws, `:45`); R2 signing config missing | Production exception JSON |

- **Caching:** None set in code.
- **Example:**

```http
GET /api/videos/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b/deovr-launch HTTP/1.1
Host: api.example.com
Cookie: stac=eyJ...
```
```json
{
  "deovrJsonUrl": "https://api.example.com/api/videos/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b/deovr-descriptor?token=5e9a0c…d41f&expires=1792753200",
  "deeplinkUrl": "deovr://https://api.example.com/api/videos/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b/deovr-descriptor?token=5e9a0c…d41f&expires=1792753200",
  "expiresAt": "2026-10-23T12:20:00.0000000+00:00"
}
```

### `GET /api/videos/{filmId}/deovr-descriptor`
- **Source:** `DeoVRController.cs:86`
- **Auth:** `[AllowAnonymous]` (`:85`). No cookie/JWT is read; authorization is solely the launch token. **No access re-check** is made here.
- **Route params:** `filmId` Guid.
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| token | string | yes | lowercase hex `HMAC-SHA256(secret, "{filmId}:{expires}")` (`DeoVRService.cs:131-136`); `filmId` formatted as lowercase hyphenated GUID; compared byte-exact in constant time (`:71-72`), so case matters |
| expires | long | effectively yes | unix seconds; missing → 0 → treated as expired → 401 |

- **Response 200:** `DeoVRDescriptorDto` — `MyHub.VideoHosting.DTOs/DeoVR/DeoVRDescriptorDto.cs:11` (explicit `[JsonPropertyName]`s)

| field | type | nullable | notes |
|---|---|---|---|
| path | string | no | signed master URL `{PublicBaseUrl}/videos/{jobId}/master.m3u8?token=…&exp=…` (`DeoVRService.cs:88, 94, 107`); TTL `Storage:R2:PlaybackTokenTtlMinutes` (default 240) |
| title | string | no | film name |
| id | int | no | `abs(first 4 bytes of filmId as Int32)` (`:109`) |
| videoLength | int | no | seconds parsed from the free-text `length` (`TimeSpan` or integer), else 0 (`:152-158`) |
| is3d | bool | no | `VideoMetadata.Is3d`, fallback `true` (`:96, 138-143`) |
| screenType | string | no | fallback `"sphere"` (`:98`) |
| stereoMode | string | no | fallback `"tb"` (`:97`) |
| thumbnailUrl | string | yes | `{Storage:R2:PublicBaseUrl}/thumbnails/{escaped thumbnailName}` (`:101-103`) |
| encodings | array | omitted when null (`DeoVRDescriptorDto.cs:50`) | always one entry `{ "name": "hls", "videoSources": [ { "resolution": 0, "url": <same as path> } ] }` (`DeoVRService.cs:117-120`); `resolution: 0` = adaptive |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | valid token | descriptor |
| 400 | `token` missing (non-nullable `string` parameter → implicit required) | ValidationProblemDetails |
| 400 | `token` empty (`:88-89`) | plain string `token query parameter is required` (shadowed by the line above) |
| 401 | expired or wrong token (`:91-95`) | ProblemDetails |
| 404 | film gone / no master key (`:98-99`) | plain string `DeoVR descriptor not available for film {filmId}.` |

- **Caching:** None set in code.
- **Example response:**

```json
{
  "path": "https://media.example.com/videos/9b8a7c6d-1e2f-4a3b-8c9d-0e1f2a3b4c5d/master.m3u8?token=q3Xr0Yb1…&exp=1792760400",
  "title": "Alpine Sunrise VR",
  "id": 1043298417,
  "videoLength": 1215,
  "is3d": true,
  "screenType": "dome",
  "stereoMode": "sbs",
  "thumbnailUrl": "https://media.example.com/thumbnails/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg",
  "encodings": [ { "name": "hls", "videoSources": [ { "resolution": 0, "url": "https://media.example.com/videos/9b8a…/master.m3u8?token=q3Xr0Yb1…&exp=1792760400" } ] }
  ]
}
```

#### Notes / quirks
- **Launch token is a bearer credential, not user-bound.** Anyone with `deovrJsonUrl` can fetch descriptors until `expires` (default 2 h); each fetch mints a **fresh** 240-min playback URL (`DeoVRService.cs:94`), so practical access can extend to ~6 h after launch.
- Launch does **not** check `VideoFormat`; 2D films also get a DeoVR launch.
- The descriptor builds the master key from `JobId`, falling back to `BlobUrl` (`DeoVRService.cs:88`); `/Playback` falls back to `HlsMasterPlaylistPath` and also requires it non-empty. For transcoded rows both point to `videos/{jobId}/master.m3u8`.
- `id` uses `Math.Abs` on an `Int32` (`DeoVRService.cs:109`); for the one GUID prefix whose value is `int.MinValue` this throws `OverflowException` → 500 (theoretical, ~1 in 2^32).
- The 401-vs-403 rule is identical to `/Playback` (keyed on the `stac` cookie name).
- The media Worker's single-origin CORS (`workers/media-delivery/src/index.ts:30-36`) is irrelevant to the native DeoVR app but applies to any browser-based player.
