# Watch progress / continue watching

- **Controller:** `MeProgressController` — `MyHub.VideoHosting.API/Controllers/MeProgressController.cs:26`
- **Route prefix:** `[Route("me/progress")]` → `/me/progress` (routing is case-insensitive). Like every `/me/*` route, it belongs to the caller.
- **Class-level attributes:** `[ApiController]`, `[Route("me/progress")]`, `[Authorize(AuthenticationSchemes = JwtBearer)]` (`:24`) — every action requires a signed-in user (the `stac` cookie, or `Authorization: Bearer <jwt>`). `[ResponseCache(NoStore = true, Location = None)]` (`:25`) → `Cache-Control: no-store`; the GET list action then sets `Cache-Control: private, no-store` + `Vary: Authorization` (KAN-164, `API/Utils/PerViewerCaching.cs`). List tiles carry the KAN-164 engagement fields (`viewCount`, `likeCount`, `likedByMe`, `inWatchlist`, `progressSeconds`; see [Blobs.md](Blobs.md)). **No `[OutputCache]`**: the output cache only caches endpoints that opt in, and `/me/*` never opts in.
- **Service:** `WatchProgressService` — `MyHub.VideoHosting.Services/Progress/WatchProgressService.cs`. **Repository:** `WatchProgressRepository` — `MyHub.VideoHosting.DAL/Repositories/WatchProgressRepository.cs`.
- **Ticket:** KAN-162. Depends on the numeric `DurationSeconds` from KAN-157.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| PUT | `/me/progress/{videoId}` | JwtBearer (any role) | Save the caller's position in the video (upsert, last write wins) |
| GET | `/me/progress?inProgress=true&pageNumber&pageSize` | JwtBearer (any role) | "Continue watching": the caller's partly watched videos, most recently updated first |

---

### `PUT /me/progress/{videoId}`
- **Source:** `MeProgressController.cs:50`
- **Route params:** `videoId` — Guid (`{videoId:guid}`), the **VideoMetadata id** (the same id `/Playback/{videoId}` takes).
- **Body:** `{ "positionSeconds": 123.4 }` (JSON number, **required**). Fractions are accepted and **floored** to whole seconds, so resuming never skips ahead.
- **Response:** `204 No Content`, no body.
- **Semantics:** `INSERT INTO "WatchProgress" ... ON CONFLICT ("UserId", "VideoId") DO UPDATE` — one row per (user, video); **last write wins** (a rewind overwrites a later position; there is no "furthest position" rule).
- **Clamping:** the stored position is clamped to `[0, durationSeconds]`. When the video has no duration yet (a legacy row not backfilled), it is clamped to `[0, 604800]` (one week) instead.
- **Visibility:** the catalog rule shared with likes and the watchlist: every existing video can be seen (the access tier gates **playback**, not visibility), so progress can be saved for any existing video. An unknown id → **404**.
- **Client throttling:** the player is expected to save about every 15 s, plus on pause and at the end.
- **Rate limit (server):** policy `WatchProgress`, fixed window **per authenticated user** (not per IP), default **30 requests / 60 s** (`RateLimiting:WatchProgress:PermitLimit`, `RateLimiting:WatchProgress:WindowSeconds`). The rate-limit middleware runs before authentication and cannot see the user, so this limit is enforced in the action, after JwtBearer, by `API/Composition/PerUserRateLimiter.cs`. Over the limit → the same `429` `application/problem+json` body with `Retry-After` as the other policies (see `deploy/RUNBOOK.md` "Rate limiting"). `GET` is not limited.

### `GET /me/progress`
- **Source:** `MeProgressController.cs:39`
- **Query params:**

| name | type | default | notes |
|---|---|---|---|
| inProgress | bool | false | `true` = "continue watching" (see the window below). `false`/absent = **every** progress row of the caller, finished ones and ones without a duration included. |
| pageNumber | int | 1 | 1-based. `< 1` is treated as 1. |
| pageSize | int | 24 | `< 1` → 24; `> 100` → 100. |

- **In-progress window:** `5 % < positionSeconds < 95 %` of `durationSeconds`, both bounds **exclusive**, computed in integer arithmetic (`20·position > duration` and `20·position < 19·duration`). **Videos without a duration are excluded** from `inProgress=true`.
- **Finished:** a position **≥ 95 %** of a known, positive duration marks the video finished. It drops out of the `inProgress=true` list, but the row is **kept**: it is still listed (with `finished: true`) when `inProgress` is not set, and a later PUT below 95 % puts it back into progress.
- **Order:** `UpdatedAt` descending (most recently updated first), then `VideoId` as a deterministic tie-break.
- **Response body (200):** `ProgressPaginatedResultDto` — the paging fields of `FilmsPaginatedResultDto` (`GET /Blobs/films`, [Blobs.md](Blobs.md)); each tile is a full catalog tile plus the progress fields:

```json
{
  "films": [ { "id": "…", "name": "…", "thumbnailUrl": "…", "isPublic": false, "includedInSubscription": true,
               "freeForRegistered": false, "hasOneTimePrice": false, "oneTimePrice": null, "owned": false,
               "durationSeconds": 1000,
               "positionSeconds": 500, "finished": false, "updatedAt": "2026-11-05T10:15:00Z", "…": "…" } ],
  "currentPage": 1,
  "totalPages": 1,
  "hasMore": false
}
```

- **Tiles** are built by the same mapper as the library list, the Featured shelf and the watchlist (`DAL/Repositories/FilmTileMapper.cs`), and `owned` is stamped by the same `FilmTileOwnership` helper, so a progress tile means exactly what a catalog tile means. Gated videos are **not** hidden: the tile flags tell the client whether the user can (still) play the video.
- **Isolation:** PUT and GET are always scoped to the caller's own `nameid`; there is no way to read or write another user's progress.

#### Status codes

| code | condition | body |
|---|---|---|
| 200 | GET | `ProgressPaginatedResultDto` |
| 204 | PUT saved | none |
| 400 | PUT without a numeric `positionSeconds` | ValidationProblemDetails |
| 401 | anonymous caller or a token/cookie that does not authenticate | JwtBearer challenge |
| 404 | PUT of an unknown video; any `videoId` that is not a GUID (route constraint) | ProblemDetails / empty |
| 429 | PUT over the per-user `WatchProgress` limit | ProblemDetails + `Retry-After` |

#### Notes
- **Deleted videos disappear:** `WatchProgress.VideoId` has an `ON DELETE CASCADE` FK to `VideosMetadata`, and the list query inner-joins the video as well.
- **User id** is the JWT `nameid` claim, stored **lowercase**, so one account has one row per video (and one rate-limit bucket).
- **Account deletion:** there is deliberately no FK from `WatchProgress.UserId` to `AspNetUsers` (same choice as `VideoLikes` and `WatchlistItems`).
- **Playback mint:** `/Playback/{videoId}` still takes no position; the client reads the position from this list (or the future per-user tile fields, KAN-164) and seeks itself.

## Storage

Table `WatchProgress` (`DAL/DAOs/WatchProgress.cs`): `UserId` (`varchar(450)`, lowercase), `VideoId` (uuid), `PositionSeconds` (int, whole seconds), `UpdatedAt` (UTC). Primary key `(UserId, VideoId)` — the uniqueness constraint behind the upsert; its leading `UserId` column serves the per-user list. Index `IX_WatchProgress_VideoId` for the FK. Rows cascade-delete with the video. "Finished" is derived, not stored. Migration `20261104175758_AddWatchProgress`.
