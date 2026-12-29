# Watchlist

- **Controller:** `MeWatchlistController` — `MyHub.VideoHosting.API/Controllers/MeWatchlistController.cs:23`
- **Route prefix:** `[Route("me/watchlist")]` → `/me/watchlist` (routing is case-insensitive). The first `/me/*` route: every resource under it belongs to the caller.
- **Class-level attributes:** `[ApiController]`, `[Route("me/watchlist")]`, `[Authorize(AuthenticationSchemes = JwtBearer)]` (`:21`) — every action requires a signed-in user (the `stac` cookie, or `Authorization: Bearer <jwt>`). `[ResponseCache(NoStore = true, Location = None)]` (`:22`) → `Cache-Control: no-store`; the GET list action then sets `Cache-Control: private, no-store` + `Vary: Authorization` (KAN-164, `API/Utils/PerViewerCaching.cs`). List tiles carry the KAN-164 engagement fields (`viewCount`, `likeCount`, `likedByMe`, `inWatchlist`, `progressSeconds`; see [Blobs.md](Blobs.md)). **No `[OutputCache]`**: the output cache only caches endpoints that opt in (`Program.cs`, no base policy), and `/me/*` never opts in.
- **Service:** `WatchlistService` — `MyHub.VideoHosting.Services/Watchlist/WatchlistService.cs`. **Repository:** `WatchlistRepository` — `MyHub.VideoHosting.DAL/Repositories/WatchlistRepository.cs`.
- **Ticket:** KAN-161.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| PUT | `/me/watchlist/{videoId}` | JwtBearer (any role) | Save the video to the caller's watchlist (idempotent) |
| DELETE | `/me/watchlist/{videoId}` | JwtBearer (any role) | Remove the video from the caller's watchlist (idempotent) |
| GET | `/me/watchlist?pageNumber&pageSize` | JwtBearer (any role) | The caller's watchlist, paged, newest-added first |

---

### `PUT /me/watchlist/{videoId}`
- **Source:** `MeWatchlistController.cs:46`
- **Route params:** `videoId` — Guid (`{videoId:guid}`), the **VideoMetadata id** (the same id `/Blobs/getMetadata?Id=` and `/Playback/{videoId}` take).
- **Body:** none. **Response:** `204 No Content`, no body.
- **Semantics:** `INSERT INTO "WatchlistItems" ... ON CONFLICT ("UserId", "VideoId") DO NOTHING`. A repeat PUT (including a concurrent one) inserts nothing and keeps the original `AddedAt`, so re-saving does not move the video to the top of the list.
- **Visibility:** the catalog rule shared with likes (KAN-160): every existing video can be seen — the access tier gates **playback**, not visibility — so a registered user may save a gated video they cannot play. An unknown id → **404**.

### `DELETE /me/watchlist/{videoId}`
- **Source:** `MeWatchlistController.cs:53`
- **Response:** always `204 No Content` for an authenticated caller — also when the item was never saved or the video does not exist (delete-if-present; the end state "not on my list" holds either way).

### `GET /me/watchlist`
- **Source:** `MeWatchlistController.cs:34`
- **Query params:**

| name | type | default | notes |
|---|---|---|---|
| pageNumber | int | 1 | 1-based. `< 1` is treated as 1. |
| pageSize | int | 24 | Same default as `GET /Blobs/films`. `< 1` → 24; `> 100` → 100. |

- **Response body (200):** the same `FilmsPaginatedResultDto` shape as `GET /Blobs/films` ([Blobs.md](Blobs.md)):

```json
{
  "films": [ { "id": "…", "name": "…", "thumbnailUrl": "…", "isPublic": false, "includedInSubscription": true,
               "freeForRegistered": false, "hasOneTimePrice": false, "oneTimePrice": null, "owned": false, "…": "…" } ],
  "currentPage": 1,
  "totalPages": 3,
  "hasMore": true
}
```

- **Order:** `AddedAt` descending (newest-added first), then `VideoId` as a deterministic tie-break.
- **Tiles** are built by the same mapper as the library list and the Featured shelf (`DAL/Repositories/FilmTileMapper.cs`), and `owned` is stamped for the caller by the same `FilmTileOwnership` helper, so a watchlist tile means exactly what a catalog tile means. Gated videos are **not** hidden: the tile flags (`isPublic`, `includedInSubscription`, `freeForRegistered`, `hasOneTimePrice`, `owned`) tell the client whether the user can play it.
- **Isolation:** the list, PUT and DELETE are always scoped to the caller's own `nameid`; there is no way to address another user's list.

#### Status codes (all three actions)

| code | condition | body |
|---|---|---|
| 200 | GET | `FilmsPaginatedResultDto` |
| 204 | PUT (saved, including the idempotent repeat); DELETE (always) | none |
| 401 | anonymous caller or a token/cookie that does not authenticate | JwtBearer challenge |
| 404 | PUT of an unknown video; any `videoId` that is not a GUID (route constraint) | ProblemDetails / empty |

#### Notes
- **Deleted videos disappear** from every watchlist: `WatchlistItems.VideoId` has an `ON DELETE CASCADE` FK to `VideosMetadata`, and the list query inner-joins the video as well.
- **User id** is the JWT `nameid` claim, stored **lowercase** (the claim may be upper-cased), so one account can never hold the same video twice.
- **Account deletion:** there is deliberately no FK from `WatchlistItems.UserId` to `AspNetUsers` (same choice as `VideoLikes` and `AnnouncementDismissals`).
- **Not exposed yet:** catalog tiles (`GET /Blobs/films`) do not say whether a video is on the caller's watchlist; per-user tile fields are KAN-164's scope.

## Storage

Table `WatchlistItems` (`DAL/DAOs/WatchlistItem.cs`): `UserId` (`varchar(450)`, lowercase), `VideoId` (uuid), `AddedAt` (UTC). Primary key `(UserId, VideoId)` — the uniqueness constraint, and its leading `UserId` column serves the per-user list; index `IX_WatchlistItems_VideoId` for the FK. Rows cascade-delete with the video. Migration `20261104174654_AddWatchlistItems`.
