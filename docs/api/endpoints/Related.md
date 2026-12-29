# Related videos ("up next")

- **Controller:** `FilmRelatedController` — `MyHub.VideoHosting.API/Controllers/FilmRelatedController.cs:22`
- **Route prefix:** `[Route("Films")]` → `/Films`. Shares the `/Films` prefix with `FilmViewsController`, `FilmLikesController`, `FeaturedController`, `FilmsAccessController` and `FilmsPromoController`.
- **Class-level attributes:** `[ApiController]`, `[Route("Films")]`. No class `[Authorize]`.
- **Service:** `FilmService.GetRelatedAsync` — `MyHub.VideoHosting.Services/FilmService.cs:70`. **Repository:** `FilmsRepository.GetRelatedAsync` — `MyHub.VideoHosting.DAL/Repositories/FilmsRepository.cs:96`.
- **Ticket:** KAN-163. Rule v1 approved 2026-10-25.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/Films/{id}/related?take=8` | anonymous, optional JwtBearer | Related videos for a video page / player "up next" rail |

---

### `GET /Films/{id}/related`
- **Source:** `FilmRelatedController.cs:45`
- **Auth:** anonymous (`[AllowAnonymous]`). The action authenticates JwtBearer itself when a token or the `stac` cookie is present, only to fill the per-user tile fields (`owned`, `likedByMe`, `inWatchlist`, `progressSeconds`). The caller never changes which videos are returned or their order.
- **Route params:**

| name | type | required | notes |
|---|---|---|---|
| id | Guid (`{id:guid}`) | yes | The **VideoMetadata id** (the same id `/Blobs/getMetadata?Id=` and `/Playback/{videoId}` take). |

- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| take | int | no (default 8) | Number of tiles, **1–24** inclusive. Outside that range → 400. |

- **Response (200):** `FilmTileDto[]` — the same tile as `GET /Blobs/films` (see `FilmTileDto` in [Blobs.md](Blobs.md)), including `thumbnailUrl`, access flags, `owned`, `viewCount`, `likeCount` and the per-user fields. At most `take` items; fewer when the catalog has fewer eligible videos (possibly `[]`).

#### Rule v1 (ordering and exclusions)
1. **Candidates** = the catalog's own set: every video **except** promo-only items (the `/about` promo pool, `AboutPromoVideos`, anti-joined exactly as on `/Blobs/films`), and **except `{id}` itself**.
2. **Same collection first:** videos whose `VideoMetadata.CollectionId` equals the source video's, most viewed first.
3. **Fill** with the remaining candidates (no collection, or another collection), most viewed first.
4. Both groups use the catalog's stable tiebreak after `ViewCount DESC`: `CreatedOn DESC, Id`. A video never appears twice.
5. A source video with **no collection** (`CollectionId = NULL`, the "default collection", which is not a real grouping) gets no same-collection group: the list is simply the most viewed catalog videos.
6. **Gated videos stay listed** (the listing is not access-filtered, the same as the catalog). The tile flags (`isPublic`, `includedInSubscription`, `freeForRegistered`, `hasOneTimePrice`, `owned`) tell the client whether the caller can play each one.

SQL: one query for the source's `CollectionId`, then one ordered query
`ORDER BY CASE WHEN "CollectionId" = @c THEN 0 ELSE 1 END, "ViewCount" DESC, "CreatedOn" DESC, "Id" LIMIT @take`,
then the shared tile mapper (active prices; for an authenticated caller also ownership and the per-user engagement query). The number of queries does not grow with `take`. There is no dedicated index for the `CASE` order; the catalog table is small and this is a single bounded scan.

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | known video | `FilmTileDto[]` |
| 400 | `take` < 1 or > 24 | plain string `take must be between 1 and 24` |
| 400 | `take` is not an integer | ValidationProblemDetails |
| 404 | unknown video, or `id` is not a GUID (route constraint) | empty |

- **Caching** (`MyHub.VideoHosting.API/Utils/PerViewerCaching.cs`, same rule as `/Blobs/films`, KAN-164): every response sends `Vary: Authorization`. An **authenticated** response also sends `Cache-Control: private, no-store`, so no shared cache may store a response built for one user. An **anonymous** response is the same for everyone and sends no `Cache-Control` (it may stay cacheable). No `[OutputCache]`.
- **Example:**

```http
GET /Films/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b/related?take=2 HTTP/1.1
Host: api.example.com
```
```json
[
  {
    "id": "7a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d",
    "name": "Evening Yoga",
    "description": "Wind-down flow",
    "thumbnailName": "7a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d.jpg",
    "thumbnailUrl": "https://media.example.com/thumbnails/7a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d.jpg",
    "isPublic": false,
    "includedInSubscription": true,
    "freeForRegistered": false,
    "hasOneTimePrice": false,
    "oneTimePrice": null,
    "owned": false,
    "length": "18:40",
    "durationSeconds": 1120,
    "viewCount": 412,
    "likeCount": 30,
    "likedByMe": false,
    "inWatchlist": false,
    "progressSeconds": null,
    "createdOn": "24.10.2026 09:00:00 +00:00",
    "blobUrl": "videos/1c2d3e4f-5a6b-4c7d-8e9f-0a1b2c3d4e5f/master.m3u8"
  }
]
```

#### Notes
- Tests: `MyHub.VideoHosting.IntegrationTests/RelatedVideosTests.cs` (ordering, self exclusion, promo exclusion, gated tiles, `take` default and bounds, 404, per-user fields and cache headers).
- The source video itself may be a promo item; it still gets a related list (only candidates are filtered).
