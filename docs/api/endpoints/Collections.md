# Collections

- **Controller:** `CollectionsController` — `MyHub.VideoHosting.API/Controllers/CollectionsController.cs:28`
- **Route prefix:** `[Route("[controller]")]` → `/Collections` (`CollectionsController.cs:25`)
- **Class-level attributes:** `[Route("[controller]")]`, `[ApiController]` (`:26`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]` (`:27`). The two GETs override with `[AllowAnonymous]`. No `[RestrictOrigin]`.

Collections ("courses") group videos and can be sold as one unit with a one-time price (`ContentTargetType.Collection`). A collection entitlement unlocks every video whose `collectionId` equals it (see access rule 7 in `Playback.md`).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/Collections` | anonymous | List all collections |
| GET | `/Collections/{id}` | anonymous | One collection with its videos |
| POST | `/Collections` | JwtBearer + policy `Admin` | Create |
| PUT | `/Collections/{id}` | JwtBearer + policy `Admin` | Rename / re-describe |
| DELETE | `/Collections/{id}` | JwtBearer + policy `Admin` | Delete (deactivates price) |
| POST | `/Collections/{id}/videos/{videoId}` | JwtBearer + policy `Admin` | Assign a video |
| DELETE | `/Collections/{id}/videos/{videoId}` | JwtBearer + policy `Admin` | Unassign a video |
| PUT | `/Collections/{id}/price` | JwtBearer + policy `Admin` | Set / replace the one-time price |
| DELETE | `/Collections/{id}/price` | JwtBearer + policy `Admin` | Remove the price |

Policy `Admin` = `RequireRole("admin")` on the JWT principal (`Program.cs:505-506`; `MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:12,17`). JwtBearer 401 = empty body + `WWW-Authenticate: Bearer`; 403 = empty body. Conventions: see `Playback.md` / `Blobs.md` headers. The request DTOs live in the API project (`<Nullable>enable</Nullable>`, `MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj:8`), so non-nullable `string` properties are implicitly required.

---

## Response DTOs

### `CollectionDto` — `MyHub.VideoHosting.DTOs/Collections/CollectionDto.cs:10`

| field | type | nullable | notes |
|---|---|---|---|
| id | Guid | no | |
| name | string | no | |
| description | string | no (stored `""` when absent, `MyHub.VideoHosting.DAL/Repositories/CollectionRepository.cs:29`) | |
| createdAtUtc | string (DateTime ISO 8601) | no | |
| videoCount | int | no | |
| hasOneTimePrice | bool | no | |
| oneTimePrice | `{ amount: long (minor units), currency: string }` | yes | `MyHub.VideoHosting.DTOs/Films/OneTimePriceInfo.cs:5` |

No thumbnail/cover image field.

### `CollectionDetailsDto` — `MyHub.VideoHosting.DTOs/Collections/CollectionDetailsDto.cs:9`

| field | type | nullable | notes |
|---|---|---|---|
| id | Guid | no | |
| name | string | no | |
| description | string | no | |
| createdAtUtc | string (DateTime) | no | |
| hasOneTimePrice | bool | no | |
| oneTimePrice | `OneTimePriceInfo` | yes | |
| videos | `CollectionVideoDto[]` | no | ordered `CreatedOn DESC` (`CollectionRepository.cs:95`) |

### `CollectionVideoDto` — `MyHub.VideoHosting.DTOs/Collections/CollectionVideoDto.cs:8`

| field | type | nullable | notes |
|---|---|---|---|
| id | Guid | no | VideoMetadata id |
| name | string | no | |
| thumbnailName | string | yes in data | |
| thumbnailUrl | string | yes | `{Storage:R2:PublicBaseUrl}/thumbnails/{thumbnailName}` (`CollectionsController.cs:42-47, 62`) |

Videos in a collection carry **no access flags, price, length or owned flag** — a client must call `/Blobs/getMetadata` per video (or match against `/Blobs/films`) to show lock state.

---

### `GET /Collections`
- **Source:** `CollectionsController.cs:51`
- **Auth:** `[AllowAnonymous]` (`:50`).
- **Params:** none. No paging/sort/filter; ordered `CreatedAtUtc DESC` (`CollectionRepository.cs:48-50`).
- **Response:** 200 `CollectionDto[]` (empty array when none).
- **Status codes:** 200; 500 on unhandled exception.
- **Caching:** None set in code.
- **Example:**

```json
[
  { "id": "7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", "name": "Beginner course", "description": "Ten lessons",
    "createdAtUtc": "2026-09-01T08:00:00Z", "videoCount": 10, "hasOneTimePrice": true,
    "oneTimePrice": { "amount": 9900, "currency": "pln" } }
]
```

### `GET /Collections/{id}`
- **Source:** `CollectionsController.cs:58`
- **Auth:** `[AllowAnonymous]` (`:57`).
- **Route params:** `id` Guid (`{id:guid}`).
- **Response:** 200 `CollectionDetailsDto`.
- **Status codes:** 200; 404 plain string `Collection not found` (`:61`); 404 empty if `id` not a GUID.
- **Caching:** None set in code.
- **Example:**

```json
{
  "id": "7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f", "name": "Beginner course", "description": "Ten lessons",
  "createdAtUtc": "2026-09-01T08:00:00Z", "hasOneTimePrice": true, "oneTimePrice": { "amount": 9900, "currency": "pln" },
  "videos": [ { "id": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b", "name": "Lesson 1",
                "thumbnailName": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg",
                "thumbnailUrl": "https://media.example.com/thumbnails/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b.jpg" } ]
}
```

### `POST /Collections`
- **Source:** `CollectionsController.cs:67`
- **Auth:** class-level JwtBearer + `Admin` policy.
- **Body:** `CreateCollectionRequest` — `MyHub.VideoHosting.API/DTOs/CollectionRequests.cs:4`

| name | type | required | notes |
|---|---|---|---|
| name | string | yes | trimmed (`:71`) |
| description | string | **yes in practice** | doc comment says optional (`CollectionRequests.cs:3`), but it is a non-nullable `string` → implicit `[Required]` → missing/null/`""` → 400 ValidationProblemDetails **[UNVERIFIED: derived from NRT + [ApiController] rules, not exercised]** |

- **Response:** **201** `CollectionDto` (`:72`, `CreatedAtAction`) with `Location: /Collections/{id}`.
- **Status codes:** 201; 400 ValidationProblemDetails; 400 plain string `Name is required` (`:70`, whitespace name); 401/403.
- **Caching:** None set in code.
- **Example:** `POST /Collections` `{ "name": "Beginner course", "description": "Ten lessons" }` → `201` + `CollectionDto` with `videoCount: 0`.

### `PUT /Collections/{id}`
- **Source:** `CollectionsController.cs:76`
- **Body:** `RenameCollectionRequest` — `CollectionRequests.cs:11` (`name`, `description`; same required rules as create).
- **Status codes:** 204; 400 ValidationProblemDetails / plain string `Name is required` (`:79`); 401/403; 404 plain string `Collection not found` (`:81`).
- **Caching:** None set in code.

### `DELETE /Collections/{id}`
- **Source:** `CollectionsController.cs:85`
- **Behaviour:** deactivates the collection's active price (local + best-effort Stripe), then deletes the row (`MyHub.VideoHosting.Services/CollectionService.cs:48-55`). Member videos get `collectionId = null` (FK `OnDelete(SetNull)`, `MyHub.VideoHosting.DAL/Contexts/AppDbContext.cs:97-99`).
- **Status codes:** 204; 404 plain string `Collection not found` (`:90`); 400 plain string `Could not delete the collection: {exception message}` (`:92-97`); 401/403.
- **Caching:** None set in code.

### `POST /Collections/{id}/videos/{videoId}`
- **Source:** `CollectionsController.cs:101`
- **Behaviour:** sets the video's `collectionId` (`CollectionRepository.cs:141-148`). A video belongs to at most one collection; assigning **moves** it from any previous collection silently.
- **Status codes:** 204; 404 plain string `Collection not found` / `Video not found` (`:107-108`); 500 ProblemDetails for unknown outcome (`:109`); 401/403.
- **Caching:** None set in code.

### `DELETE /Collections/{id}/videos/{videoId}`
- **Source:** `CollectionsController.cs:114`
- **Behaviour / quirk:** the service checks the collection exists, then calls `UnassignVideo(videoId)` which sets `collectionId = null` **without checking the video is in collection `{id}`** (`CollectionService.cs:64-69`; `CollectionRepository.cs:150-157`). `DELETE /Collections/A/videos/v` therefore also detaches `v` from collection B.
- **Status codes:** 204; 404 plain string `Collection not found` / `Video not found` (`:120-121`); 401/403.
- **Caching:** None set in code.

### `PUT /Collections/{id}/price`
- **Source:** `CollectionsController.cs:127`
- **Body:** `OneTimePriceInfo` — `OneTimePriceInfo.cs:5`

| name | type | required | notes |
|---|---|---|---|
| amount | long | yes (`> 0`, checked in service) | minor units |
| currency | string | yes | ISO code; non-nullable → implicit required |

- **Behaviour:** validates, refuses below Stripe minimum, requires a configured subscription product, then **deactivates the current price and creates a new one** (`CollectionService.cs:71-93`). Repricing is supported (unlike `PUT /Films/{id}/access`).
- **Status codes:**

| code | condition | body |
|---|---|---|
| 204 | Ok | empty |
| 400 | invalid/missing body | ValidationProblemDetails |
| 400 | `PriceRequired` (`:136`) | plain string `A one-time price (amount + currency) is required.` |
| 400 | `PaymentsNotConfigured` (`:137`) | plain string `Payments are not configured for this deployment (no Stripe product to attach the price to).` |
| 400 | `PriceBelowStripeMinimum` (`:140-144`) | `{ "code": "price-below-stripe-minimum", "message": "…" }` (`MyHub.VideoHosting.Contracts/Payments/StripeMinimumChargePolicy.cs:28,128-134`) |
| 400 | exception (`:148-153`) | plain string `Could not set the collection price: {exception message}` |
| 404 | `NotFound` (`:135`) | plain string `Collection not found` |
| 500 | unknown outcome (`:145`) | ProblemDetails |
| 401/403 | JwtBearer | empty |

- **Caching:** None set in code.
- **Example:** `PUT /Collections/7c1d…/price` `{ "amount": 9900, "currency": "pln" }` → `204`.
- **Quirk:** the old price is deactivated (`CollectionService.cs:88`) before the Stripe create (`:90`); if the create throws, the collection is left with **no** active price.

### `DELETE /Collections/{id}/price`
- **Source:** `CollectionsController.cs:157`
- **Status codes:** 204 (also when there was no price); 404 plain string `Collection not found` (`:162`); 400 plain string `Could not remove the collection price: {exception message}` (`:164-168`); 401/403.
- **Caching:** None set in code.
