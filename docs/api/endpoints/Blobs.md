# Blobs

- **Controller:** `BlobsController` — `MyHub.VideoHosting.API/Controllers/BlobsController.cs:21`
- **Route prefix:** `[Route("[controller]")]` → `/Blobs` (`BlobsController.cs:19`)
- **Class-level attributes:** `[Route("[controller]")]`, `[ApiController]` (`:20`). No class-level `[Authorize]`, no `[RestrictOrigin]`.

Despite the name, this is the **film catalogue** controller: the public library listing, single-film metadata, and admin metadata edit/create/delete. No blobs are uploaded here (uploads: `Processing.md`).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/Blobs/films` | anonymous (JWT optional, only stamps `owned` and the per-user fields) | Paginated library listing with name search and `sort=newest\|views\|likes` |
| GET | `/Blobs/marketingFilms` | JwtBearer + policy `Admin` | Same listing restricted to /about promo films |
| GET | `/Blobs/getMetadata?Id=` | anonymous (JWT optional, only stamps the per-user fields) | One film's metadata |
| PATCH | `/Blobs/editMetadata` | JwtBearer, roles `admin,ADMIN` | Edit name + description |
| POST | `/Blobs` | JwtBearer, roles `admin,ADMIN` | Insert a raw metadata row (legacy) |
| DELETE | `/Blobs/deleteVideo?Id=` | JwtBearer, roles `admin,ADMIN` | Delete a film's R2 objects and metadata |

Conventions: see `Playback.md` header. With `[ApiController]` and `<Nullable>enable</Nullable>` (API and DTO projects, `MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj:8`, `MyHub.VideoHosting.DTOs/MyHub.VideoHosting.DTOs.csproj:9`), non-nullable `string` action parameters and DTO properties are implicitly `[Required]` (null or empty string → 400 ValidationProblemDetails).

JwtBearer 401/403 on the protected endpoints: 401 empty body + `WWW-Authenticate: Bearer`; 403 empty body.

---

## Shared response DTOs

### `FilmsPaginatedResultDto` — `MyHub.VideoHosting.DTOs/Films/FilmsPaginatedResultDto.cs:9`

| field | type | nullable | notes |
|---|---|---|---|
| films | `FilmTileDto[]` | no (empty array when none) | `:11` |
| currentPage | int | no | echoes `pageNumber` (`MyHub.VideoHosting.DAL/Repositories/FilmsRepository.cs:91`) |
| totalPages | int | no | `ceil(total / pageSize)` (`FilmsRepository.cs:92`) |
| hasMore | bool | no | `pageNumber * pageSize < total` (`FilmsRepository.cs:93`) |

There is no `totalCount` field.

### `FilmTileDto` — `MyHub.VideoHosting.DTOs/Films/FilmTileDto.cs:9`

| field | type | nullable | notes |
|---|---|---|---|
| id | Guid | no | VideoMetadata id — use for `/Playback/{id}` |
| name | string | no | |
| description | string | possibly null in data | |
| thumbnailName | string | yes (null when no poster) | e.g. `{id}.jpg` |
| thumbnailUrl | string | yes | `{Storage:R2:PublicBaseUrl}/thumbnails/{thumbnailName}`; null if no thumbnail or base URL unset (`BlobsController.cs:36-41`) |
| isPublic | bool | no | access state Free |
| includedInSubscription | bool | no | |
| freeForRegistered | bool | no | |
| hasOneTimePrice | bool | no | an active one-time price exists |
| oneTimePrice | `{ amount: long, currency: string }` | yes | `OneTimePriceInfo.cs:5`; null when no price or amount unknown |
| owned | bool | no | viewer holds a non-withdrawn entitlement (video or its collection); ignores cooling-off; always false anonymous (`FilmTileDto.cs:31-38`; `MyHub.VideoHosting.DAL/Repositories/EntitlementRepository.cs:85-132`) |
| length | string | possibly null | **free text** entered at upload (`Processing` `length` field) — not a computed duration. Kept unchanged for existing clients |
| durationSeconds | int | yes | numeric duration in whole seconds, ffprobe'd from the source at transcode (KAN-157, `FilmTileDto.cs`). Null for a video transcoded before the column existed until the admin backfill (`POST /Processing/duration-backfill`) has run, or when the probe returned nothing |
| viewCount | long | no | total counted views, `VideoMetadata.ViewCount` (KAN-159, [Views.md](Views.md)). Same for every caller |
| likeCount | int | no | number of registered users who like the video, `VideoMetadata.LikeCount` (KAN-160, [Likes.md](Likes.md)). Same for every caller |
| likedByMe | bool | no | the **authenticated** caller likes the video. Always `false` for an anonymous caller (KAN-164) |
| inWatchlist | bool | no | the video is on the **authenticated** caller's watchlist ([Watchlist.md](Watchlist.md)). Always `false` for an anonymous caller (KAN-164) |
| progressSeconds | int | yes | the **authenticated** caller's saved position in whole seconds ([Progress.md](Progress.md)); `null` when none is saved, and always `null` for an anonymous caller (KAN-164) |
| createdOn | string | no | `DateTimeOffset.ToString()` with the **request's current culture** (`FilmsRepository.cs:77`) — not ISO 8601; format varies with request localization |
| blobUrl | string | possibly null | storage-relative master key, e.g. `videos/{jobId}/master.m3u8` (not a playable URL) |

The five engagement fields come from `IEngagementFields` (`MyHub.VideoHosting.DTOs/Films/IEngagementFields.cs`) and are filled by the shared `FilmTileMapper` (`MyHub.VideoHosting.DAL/Repositories/FilmTileMapper.cs`), so they mean the same on every surface that emits tiles: `/Blobs/films`, `/Blobs/marketingFilms`, `/Films/featured`, `/me/watchlist`, `/me/progress`. The counts are read from the loaded row. The three per-user fields are filled by **one** batched SQL query per page (`ViewerEngagement.StampAsync`, three correlated sub-selects over the page's ids, each served by its table's `(UserId, VideoId)` primary key). No query is issued for an anonymous caller. The marketing page sections (`VideoShowcase`) are rendered anonymously and output-cached, so they never carry per-user values.

Not present on tiles: categories/tags, studio/creator/owner, VR flag, collection id, promo flag.

### `VideoMetadataDto` — `MyHub.VideoHosting.DTOs/Films/VideoMetadataDto.cs:9`

| field | type | nullable | notes |
|---|---|---|---|
| id | Guid | no | |
| name | string | no | |
| description | string | possibly null in data | |
| length | string | possibly null | free text |
| durationSeconds | int | yes | numeric duration in whole seconds (ffprobe'd at transcode, KAN-157); null when unknown — see the tile table |
| viewCount | long | no | as on the tile |
| likeCount | int | no | as on the tile |
| likedByMe | bool | no | as on the tile: authenticated caller only, `false` anonymous |
| inWatchlist | bool | no | as on the tile: authenticated caller only, `false` anonymous |
| progressSeconds | int | yes | as on the tile: authenticated caller only, `null` anonymous or when none is saved |
| thumbnailName | string | yes in data | |
| thumbnailUrl | string | yes | enriched by controller (`BlobsController.cs:92`) |
| blobUrl | string | possibly null | storage-relative master key |
| isPublic | bool | no | |
| includedInSubscription | bool | no | |
| freeForRegistered | bool | no | |
| hasOneTimePrice | bool | no | |
| oneTimePrice | `OneTimePriceInfo` | yes | |
| isAboutPromo | bool | no | promo films are playable by anyone (`VideoMetadataDto.cs:49-51`) |
| commentsEnabled | bool | no | per-video comments switch |
| createdOn | string (DateTimeOffset ISO 8601) | no | |
| collectionId | Guid | yes | |
| jobId | Guid | yes | R2 prefix id |
| is3d | bool | yes | non-null ⇒ VR film (`:69-71`) |
| stereoMode | string | yes | `tb`/`sbs`/`off` |
| screenType | string | yes | `sphere`/`dome`/`flat`/`fisheye`/`mkx200`/`rf52` |

Not present: categories/tags, studio/creator, available qualities.

The per-user fields are only filled on `GET /Blobs/getMetadata` (`FilmsRepository.GetVideoMetadata(id, viewerUserId)`). Internal callers of the one-argument overload (DeoVR, comments, access, delete) always get `false`/`false`/`null`.

---

### `GET /Blobs/films`
- **Source:** `MyHub.VideoHosting.API/Controllers/BlobsController.cs:55`
- **Auth:** anonymous (no attribute; no class `[Authorize]`). The action authenticates JwtBearer itself (`:47-51`) only to stamp `owned`, `likedByMe`, `inWatchlist` and `progressSeconds`; the caller never changes which films are returned or their order.
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| search | string | no (default `""`) | case-insensitive substring match on **name only** (`FilmsRepository.cs:55-58`) |
| pageNumber | int | no (default 1) | 1-based. No lower-bound check (see quirks) |
| pageSize | int | no (default 24) | No bounds check |
| sort | string | no (default `newest`) | `newest`, `views` or `likes`, case-insensitive (KAN-164, `BlobsController.TryParseSort`, `:72`). Omitted or empty = `newest`. Anything else (including numbers) → 400 |

- **Sorting** (`FilmsRepository.cs:71-76`, enum `MyHub.VideoHosting.Contracts/Enums/CatalogSort.cs`). Every order ends with the same stable tiebreak, so paging never repeats or skips a film:

| sort | ORDER BY | index |
|---|---|---|
| `newest` (default) | `CreatedOn DESC, Id` | none needed. This is the order the list always had; `Id` only settles exact `CreatedOn` ties |
| `views` | `ViewCount DESC, CreatedOn DESC, Id` | `IX_VideosMetadata_ViewCount_CreatedOn_Id` (DESC, DESC, ASC) |
| `likes` | `LikeCount DESC, CreatedOn DESC, Id` | `IX_VideosMetadata_LikeCount_CreatedOn_Id` (DESC, DESC, ASC) |

  The indexes come from migration `20261104181047_AddCatalogSortIndexes` (index-only). `Id` sorts as PostgreSQL `uuid` (byte order).
- **Filtering:** no category, tag, access-state, format, duration or date filter parameters exist. /about promo films are **excluded** (`FilmsRepository.cs:52-54`). Gated films are listed (listing is not access-filtered).
- **Response:** 200 `FilmsPaginatedResultDto`.
- **Status codes:** 200; 400 plain string `sort must be one of: newest, views, likes` for an unknown `sort`; 400 ValidationProblemDetails if `pageNumber`/`pageSize` are not integers; 500 on unhandled exception.
- **Queries per page:** count + page + active prices, then for an authenticated caller only, 2 ownership queries + 1 per-user engagement query. The number does not grow with `pageSize` (asserted by `IntegrationTests/CatalogSortAndViewerFieldsTests.cs`).
- **Caching** (`MyHub.VideoHosting.API/Utils/PerViewerCaching.cs`, `BlobsController.cs:66`): every response sends `Vary: Authorization`. An **authenticated** response also sends `Cache-Control: private, no-store`, so no shared cache (Cloudflare, a proxy) may store it. An **anonymous** response is the same for everyone and sends no `Cache-Control` (unchanged; it may stay cacheable). The endpoint has no `[OutputCache]`, and the output cache has no base policy, so nothing is cached server-side. Cloudflare edge, read on 2026-11-05: `GET https://api.myhub.com.pl/Blobs/films?pageSize=1` (anonymous, twice) → `cf-cache-status: DYNAMIC`, i.e. no Cache Rule caches this path. Authenticated responses are additionally `no-store`.
- **Example:**

```http
GET /Blobs/films?search=yoga&pageNumber=1&pageSize=2&sort=views HTTP/1.1
Host: api.example.com
```
```json
{
  "films": [
    {
      "id": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b",
      "name": "Morning Yoga",
      "description": "20-minute flow",
      "thumbnailName": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg",
      "thumbnailUrl": "https://media.example.com/thumbnails/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg",
      "isPublic": false,
      "includedInSubscription": true,
      "freeForRegistered": false,
      "hasOneTimePrice": true,
      "oneTimePrice": { "amount": 2999, "currency": "pln" },
      "owned": false,
      "length": "20:15",
      "durationSeconds": 1215,
      "viewCount": 1532,
      "likeCount": 87,
      "likedByMe": false,
      "inWatchlist": false,
      "progressSeconds": null,
      "createdOn": "23.10.2026 10:15:02 +00:00",
      "blobUrl": "videos/9b8a7c6d-1e2f-4a3b-8c9d-0e1f2a3b4c5d/master.m3u8"
    }
  ],
  "currentPage": 1,
  "totalPages": 3,
  "hasMore": true
}
```
- **Notes / quirks:**
  - `pageNumber <= 0` produces a negative `Skip` (`FilmsRepository.cs:64`) — **[UNVERIFIED]** expected to fail in EF/Npgsql → 500.
  - `pageSize = 0` divides by zero in `double` (`:92`) and casts Infinity/NaN to `int` — **[UNVERIFIED]** resulting `totalPages` value is undefined-looking (likely `int.MinValue`). `pageSize` has no upper cap.
  - `search` parameter has a default value, so it is not treated as required despite being a non-nullable string **[UNVERIFIED: relies on ASP.NET Core treating parameters with defaults as optional]**.

### `GET /Blobs/marketingFilms`
- **Source:** `BlobsController.cs:72`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearer, Policy = RoleNames.AdminPolicy)]` (`:71`); policy `Admin` = `RequireRole("admin")` (`Program.cs:505-506`, `MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:12,17`).
- **Query params:** `search` (default `""`), `pageNumber` (default 1), `pageSize` (default **100**). Same semantics as `/Blobs/films`.
- **Behaviour:** only films that ARE /about promos (`FilmsRepository.cs:52-53`), sorted `CreatedOn DESC, Id` (no `sort` parameter on this endpoint). Tiles carry the same engagement fields as `/Blobs/films`.
- **Response:** 200 `FilmsPaginatedResultDto`.
- **Status codes:** 200; 401 (no/invalid JWT, empty body); 403 (not admin, empty body); 400 non-integer paging.
- **Caching:** same rule as `/Blobs/films` (`BlobsController.cs:97`). The caller is always authenticated here, so the response is always `Cache-Control: private, no-store` + `Vary: Authorization`.
- **Example:** `GET /Blobs/marketingFilms` with admin `stac` cookie → same shape as above.

### `GET /Blobs/getMetadata`
- **Source:** `BlobsController.cs:84`
- **Auth:** anonymous. Metadata of gated films is **not** access-filtered. A JWT, when present, is authenticated only to fill `likedByMe`, `inWatchlist` and `progressSeconds` (KAN-164).
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| Id | string | yes | must parse as GUID (`:87`). Binding is case-insensitive (`id=` works). |

- **Response:** 200 `VideoMetadataDto` with `thumbnailUrl` enriched (`:92-93`).
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | found | `VideoMetadataDto` |
| 400 | `Id` missing (implicit required, non-nullable string) | ValidationProblemDetails |
| 400 | `Id` not a GUID (`:102`) | plain string `Id should be a valid GUID` |
| 404 | not found (`:97`) | plain string `Video has not been found` |

- **Caching:** same rule as `/Blobs/films` (`BlobsController.cs:114`, 200 only): `Vary: Authorization` always; `Cache-Control: private, no-store` when authenticated; no `Cache-Control` when anonymous.
- **Example:**

```http
GET /Blobs/getMetadata?Id=3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b HTTP/1.1
Host: api.example.com
```
```json
{
  "id": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b",
  "name": "Morning Yoga",
  "description": "20-minute flow",
  "length": "20:15",
  "durationSeconds": 1215,
  "viewCount": 1532,
  "likeCount": 87,
  "likedByMe": true,
  "inWatchlist": false,
  "progressSeconds": 412,
  "thumbnailName": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg",
  "thumbnailUrl": "https://media.example.com/thumbnails/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg",
  "blobUrl": "videos/9b8a7c6d-1e2f-4a3b-8c9d-0e1f2a3b4c5d/master.m3u8",
  "isPublic": false,
  "includedInSubscription": true,
  "freeForRegistered": false,
  "hasOneTimePrice": false,
  "oneTimePrice": null,
  "isAboutPromo": false,
  "commentsEnabled": true,
  "createdOn": "2026-10-23T10:15:02.123+00:00",
  "collectionId": null,
  "jobId": "9b8a7c6d-1e2f-4a3b-8c9d-0e1f2a3b4c5d",
  "is3d": null,
  "stereoMode": null,
  "screenType": null
}
```

### `PATCH /Blobs/editMetadata`
- **Source:** `BlobsController.cs:109`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearer, Roles = "admin,ADMIN")]` (`:108`) — JWT role claim.
- **Body:** `VideoMetadataDto` (`VideoMetadataDto.cs:9`, fields as above). Only `id`, `name`, `description` are used (`FilmsRepository.cs:113-124`); access flags and price are ignored (`BlobsController.cs:111-112`). Because of NRT implicit-required validation, `name`, `description`, `length`, `thumbnailName` and `blobUrl` must be present and non-empty, or the request 400s before reaching the action **[UNVERIFIED: derived from framework rules, not exercised]**.
- **Response:** 200 — the **request body echoed back** (`FilmsRepository.cs:128`), not the stored row (e.g. a submitted `isPublic:true` is echoed though not persisted).
- **Status codes:** 200; 400 ValidationProblemDetails (bad/missing body or required fields); 401/403 (JwtBearer, empty); 404 plain string `Video with such an ID has not been found` (`BlobsController.cs:118`).
- **Caching:** None set in code.
- **Example:**

```http
PATCH /Blobs/editMetadata HTTP/1.1
Content-Type: application/json
Cookie: stac=eyJ...

{ "id": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b", "name": "Morning Yoga (new)", "description": "Updated", "length": "20:15",
  "thumbnailName": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg", "blobUrl": "videos/9b8a…/master.m3u8", "createdOn": "2026-10-23T10:15:02Z" }
```
→ `200` with the same object.

### `POST /Blobs`
- **Source:** `BlobsController.cs:123`
- **Auth:** JwtBearer, roles `admin,ADMIN` (`:122`).
- **Body:** `VideoMetadataDto`. Persists only `id, blobUrl, createdOn, description, length, name, thumbnailName, isPublic, includedInSubscription` (`FilmsRepository.cs:100-103`). **No `JobId`/`HlsMasterPlaylistPath` is written**, so the row is not playable via `/Playback` (404 "no completed transcode"). Legacy path; normal videos are created by the transcode job.
- **Response:** **201** with the saved basic DTO (`CreatedObjectResult`, `MyHub.VideoHosting.API/Utils/CreatedObjectResult.cs:10-15`); no `Location` header. Only constructor fields are set (`FilmsRepository.cs:106`), so flags come back as defaults.
- **Status codes:** 201; 400 ValidationProblemDetails; 400 plain string `SaveVideoMetadata returned null!` (`:132`); 400 plain string = exception message (e.g. duplicate id) (`:134-139`); 401/403.
- **Caching:** None set in code.

### `DELETE /Blobs/deleteVideo`
- **Source:** `BlobsController.cs:145`
- **Auth:** JwtBearer, roles `admin,ADMIN` (`:144`).
- **Query params:** `Id` (string, required by NRT, must be GUID).
- **Behaviour:** deletes R2 prefix derived from `blobUrl` (`videos/{jobId}/`) and `thumbnails/{id}.jpg`, then the row (`MyHub.VideoHosting.Services/FilmService.cs:29-48`). Non-existent id → no-op.
- **Status codes:** 204 (also for an unknown id); 400 plain string `Id supplied in an argument is not a valid GUID` (`:150`); 400 ValidationProblemDetails when `Id` missing; 401/403; 500 if R2 delete throws (fail-loud, row kept, `FilmService.cs:25-27`).
- **Caching:** None set in code.
- **Example:** `DELETE /Blobs/deleteVideo?Id=3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b` → `204`.
