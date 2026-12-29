# AboutPromos (About-page promo carousel)

- **Controller:** `AboutPromosController` — `MyHub.VideoHosting.API/Controllers/AboutPromosController.cs`
- **Route prefix:** `/About` (`[Route("About")]`, `AboutPromosController.cs:16`). It shares the prefix with `AboutController` (see [About.md](About.md)), and its actions add `promos` / `promos/order`.
- **Class-level attributes:** `[ApiController]` (`AboutPromosController.cs:17`). No class-level `[Authorize]`.
- Marking a film as a promo is **not** done here: that is `PUT /Films/{id}/promo` with body `SetPromoRequest` (`MyHub.VideoHosting.DTOs/About/PromoDtos.cs:7`), documented with the films controller.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/About/promos` | anonymous | Ordered promo films, each with a poster URL and a signed HLS manifest URL |
| PUT | `/About/promos/order` | roles `admin,ADMIN` (JwtBearer) | Rewrite the carousel order |

---

### `GET /About/promos`
- **Source:** `MyHub.VideoHosting.API/Controllers/AboutPromosController.cs:42`
- **Auth:** anonymous, explicit `[AllowAnonymous]` (`AboutPromosController.cs:41`).
- **Route params / Query params / Body:** none.
- **Response:** `200`, a JSON array of `PromoVideoDto` (`MyHub.VideoHosting.DTOs/About/PromoDtos.cs:20`), in carousel order (`AboutPromoVideos.Position` ascending — `MyHub.VideoHosting.DAL/Repositories/AboutPromoRepository.cs:27-28`). An empty array means there are no promos.

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `metadataId` | GUID string | no | Video metadata id (`PromoDtos.cs:22`). |
  | `posterUrl` | string | yes | `{Storage:R2:PublicBaseUrl}/thumbnails/{thumbnailName}` (`AboutPromosController.cs:33-36`). `null` when the film has no thumbnail or `Storage:R2:PublicBaseUrl` is not configured. |
  | `manifestUrl` | string | no | Signed HLS master playlist URL: `{PublicBaseUrl}/videos/{jobId}/master.m3u8?token={hmac}&exp={unixSeconds}` (`MyHub.VideoHosting.Infrastructure/Storage/R2PlaybackUrlProvider.cs:31-49`). The key comes from `VideoStorageKeys.MasterPlaylistKey(JobId, HlsMasterPlaylistPath)` (`AboutPromosController.cs:53`), which uses the legacy stored path when there is no job id. |
  | `expiresAt` | string (ISO-8601 `DateTimeOffset`) | no | Token expiry: now + `Storage:R2:PlaybackTokenTtlMinutes`, default 240 min, and a non-positive value falls back to 240 (`R2PlaybackUrlProvider.cs:41-42`; `MyHub.VideoHosting.Infrastructure/Storage/R2Options.cs:40`). |

- **Filtering:** a promo whose master key is empty (transcode not finished, no legacy path) is **skipped** (`AboutPromosController.cs:53-54`). Every URL is issued through the 2D (R2) provider regardless of the film's format (`AboutPromosController.cs:48-55`). There is no access check: promo films are treated as publicly playable (class summary, `AboutPromosController.cs:13-15`).
- **Status codes:**
  - `200` — array (possibly empty).
  - `500` — `R2PlaybackUrlProvider` throws `InvalidOperationException` when `Storage:R2:PublicBaseUrl` or `Storage:R2:PlaybackSigningSecret` is not configured (`R2PlaybackUrlProvider.cs:33-36`). This happens as soon as at least one promo has a master key, so **the whole list fails**, not one item. Also on DB errors.
- **Caching:** None set in code. The URLs expire, so cache client-side for at most `expiresAt`.
- **Example:**
  ```http
  GET /About/promos HTTP/1.1
  Host: api.example.com
  ```
  ```json
  [
    {
      "metadataId": "3f1c2b8e-1d2a-4c55-9a0e-6b7f0c1d2e3f",
      "posterUrl": "https://media.example.com/thumbnails/3f1c2b8e.jpg",
      "manifestUrl": "https://media.example.com/videos/9a8b7c6d-0000-4000-8000-000000000001/master.m3u8?token=AbC123&exp=1793000000",
      "expiresAt": "2026-10-23T14:00:00+00:00"
    }
  ]
  ```

---

### `PUT /About/promos/order`
- **Source:** `MyHub.VideoHosting.API/Controllers/AboutPromosController.cs:71`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]` (`AboutPromosController.cs:20,70`). The JwtBearer scheme reads the `stac` cookie, or the `Authorization: Bearer` header when no `stac` cookie is present (`Program.cs:462-470`). The caller needs role `admin` or `ADMIN`.
- **Body:** `ReorderPromosRequest` (`MyHub.VideoHosting.DTOs/About/PromoDtos.cs:13`)

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `orderedVideoIds` | GUID[] | yes | Must contain **exactly** the current promo set: same count, no duplicates, same members (`MyHub.VideoHosting.Services/AboutPromoService.cs:45-56`). The new position is the array index. |

- **Response:** `204 No Content` on success (`AboutPromosController.cs:75`).
- **Status codes:**
  - `204` — reordered.
  - `400` text/plain `"orderedVideoIds must be exactly the current promo set."` (`AboutPromosController.cs:75`) — set mismatch.
  - `400` ValidationProblemDetails (`[ApiController]`) — malformed JSON, a non-GUID entry, or `orderedVideoIds: null` (the non-nullable reference type is implicitly required). The `BadRequest("Request body is required")` at `AboutPromosController.cs:73` is effectively unreachable, because `[ApiController]` rejects a null body first.
  - `401` — no or invalid JWT. Empty body, `WWW-Authenticate: Bearer`.
  - `403` — JWT lacks the role. Empty body.
  - `500` — unhandled.
- **Caching:** None set in code.
- **Example:**
  ```http
  PUT /About/promos/order HTTP/1.1
  Host: api.example.com
  Content-Type: application/json
  Cookie: stac=<jwt>

  { "orderedVideoIds": ["3f1c2b8e-1d2a-4c55-9a0e-6b7f0c1d2e3f", "7a6b5c4d-1111-4222-8333-444455556666"] }
  ```
  `HTTP/1.1 204 No Content`
- **Notes:** the check-then-write in `ReorderAsync` is not transactional (`AboutPromoService.cs:48-55`), so a concurrent promo mark/unmark can race. **[UNVERIFIED]** what `SetOrderAsync` does with an id that was removed in between; not traced.
