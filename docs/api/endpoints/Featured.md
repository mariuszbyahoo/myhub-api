# Featured

- **Controller:** `FeaturedController` — `MyHub.VideoHosting.API/Controllers/FeaturedController.cs:22`
- **Route prefix:** `[Route("Films")]` → `/Films` (`FeaturedController.cs:20`). Shares `/Films` with `FilmsAccessController` and `FilmsPromoController`.
- **Class-level attributes:** `[Route("Films")]`, `[ApiController]` (`:21`). No class-level `[Authorize]`, no `[RestrictOrigin]`.

The editorial "Featured" (Polecane) shelf. Reading is public; curation is admin-only. Featuring never affects access (`:15-19`).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/Films/featured` | anonymous (JWT optional, stamps `owned`) | Ordered shelf of film tiles |
| POST | `/Films/featured` | JwtBearer, roles `admin,ADMIN` | Append a video to the shelf |
| DELETE | `/Films/featured/{videoId}` | JwtBearer, roles `admin,ADMIN` | Remove a video from the shelf |
| PUT | `/Films/featured/order` | JwtBearer, roles `admin,ADMIN` | Rewrite shelf order |

Conventions: see `Playback.md` / `Blobs.md` headers (camelCase JSON; `[ApiController]`; NRT implicit-required → 400 ValidationProblemDetails). JwtBearer 401 = empty body + `WWW-Authenticate: Bearer`; 403 = empty body. Admin role check is the **JWT role claim** (`AdminRoles = "admin,ADMIN"`, `:24`).

---

### `GET /Films/featured`
- **Source:** `MyHub.VideoHosting.API/Controllers/FeaturedController.cs:45`
- **Auth:** `[AllowAnonymous]` (`:44`). Authenticates JwtBearer itself only to stamp `owned` and the per-user fields `likedByMe`, `inWatchlist`, `progressSeconds` (`:50-51`).
- **Params:** none. No paging (whole shelf).
- **Response:** 200 JSON array of `FilmTileDto` (`MyHub.VideoHosting.DTOs/Films/FilmTileDto.cs:9`; full field table in `Blobs.md`, including `viewCount`, `likeCount` and the per-user fields, KAN-164) in shelf `Position` order (`MyHub.VideoHosting.DAL/Repositories/FeaturedRepository.cs:26-29`); `thumbnailUrl` enriched (`:52`). `createdOn` is the culture-dependent `DateTimeOffset.ToString()` string (`FeaturedRepository.cs:41`). `owned` stamped by `FilmTileOwnership` (`MyHub.VideoHosting.Services/FeaturedService.cs:26-31`).
- **Status codes:** 200 (empty array when nothing featured); 500 on unhandled exception.
- **Caching:** KAN-164, `MyHub.VideoHosting.API/Utils/PerViewerCaching.cs`: `Vary: Authorization` always; `Cache-Control: private, no-store` when the caller is authenticated; no `Cache-Control` when anonymous.
- **Example:**

```http
GET /Films/featured HTTP/1.1
Host: api.example.com
```
```json
[
  {
    "id": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b",
    "name": "Morning Yoga",
    "description": "20-minute flow",
    "thumbnailName": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg",
    "thumbnailUrl": "https://media.example.com/thumbnails/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg",
    "isPublic": true,
    "includedInSubscription": false,
    "freeForRegistered": false,
    "hasOneTimePrice": false,
    "oneTimePrice": null,
    "owned": false,
    "length": "20:15",
    "createdOn": "10/23/2026 10:15:02 AM +00:00",
    "blobUrl": "videos/9b8a7c6d-1e2f-4a3b-8c9d-0e1f2a3b4c5d/master.m3u8"
  }
]
```

### `POST /Films/featured`
- **Source:** `FeaturedController.cs:59`
- **Auth:** JwtBearer, roles `admin,ADMIN` (`:58`).
- **Body:** `FeaturedAddDto` — `MyHub.VideoHosting.DTOs/Films/FeaturedRequests.cs:7`

| name | type | required | notes |
|---|---|---|---|
| videoId | Guid | yes (checked in code) | `Guid.Empty`/missing → 400 |

- **Behaviour:** appends at `max(Position)+1`; idempotent if already featured (`FeaturedRepository.cs:62-83`).
- **Status codes:** 204; 400 plain string `videoId is required` (`:61`); 400 ValidationProblemDetails (empty/invalid body); 401/403; 404 plain string `Video not found` (`:63`).
- **Caching:** None set in code.
- **Example:** `POST /Films/featured` `{ "videoId": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b" }` → `204`.

### `DELETE /Films/featured/{videoId}`
- **Source:** `FeaturedController.cs:70`
- **Auth:** JwtBearer, roles `admin,ADMIN` (`:69`).
- **Route params:** `videoId` Guid (`{videoId:guid}`).
- **Status codes:** 204 always (idempotent, also when not featured or unknown) (`:72-73`; `FeaturedRepository.cs:85-93`); 401/403; 404 empty when not a GUID.
- **Caching:** None set in code.

### `PUT /Films/featured/order`
- **Source:** `FeaturedController.cs:81`
- **Auth:** JwtBearer, roles `admin,ADMIN` (`:80`).
- **Body:** `FeaturedOrderDto` — `FeaturedRequests.cs:13`

| name | type | required | notes |
|---|---|---|---|
| orderedVideoIds | Guid[] | yes | must be exactly the current featured set, no duplicates |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 204 | order rewritten gaplessly 0..n-1 (`FeaturedRepository.cs:95-107`) | empty |
| 400 | missing body or missing `orderedVideoIds` (implicit required on non-nullable list) | ValidationProblemDetails |
| 400 | `orderedVideoIds` null after binding (`:84`) | plain string `orderedVideoIds is required` (effectively shadowed by the line above) |
| 400 | duplicates (`:85-86`) | plain string `orderedVideoIds contains duplicates` |
| 400 | set ≠ current set (`:89-91`) | plain string `orderedVideoIds must be exactly the current featured set — it was changed elsewhere (a video added, removed, or deleted). Refresh the list and reorder again.` |
| 401/403 | JwtBearer | empty |

- **Caching:** None set in code.

#### Notes
- Featured and /about promo are mutually exclusive: marking a film as promo removes its Featured row (`MyHub.VideoHosting.DAL/Repositories/AboutPromoRepository.cs:51-54`). Unlike `/Blobs/films`, the shelf itself does not filter promos.
- The shelf lists gated films too; playback is still gated at `/Playback`.
