# FilmsPromo

- **Controller:** `FilmsPromoController` — `MyHub.VideoHosting.API/Controllers/FilmsPromoController.cs:15`
- **Route prefix:** `[Route("Films")]` → `/Films` (`FilmsPromoController.cs:13`). Shares `/Films` with `FeaturedController` and `FilmsAccessController`.
- **Class-level attributes:** `[Route("Films")]`, `[ApiController]` (`:14`). No class-level `[Authorize]`, no `[RestrictOrigin]`.

Admin: mark or unmark a film as an /about promo. A promo film is **playable by anyone, including anonymous visitors** (access rule 2 in `Playback.md`), is hidden from `/Blobs/films`, and listed by `/Blobs/marketingFilms`.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| PUT | `/Films/{id}/promo` | JwtBearer, roles `admin,ADMIN` | Mark / unmark as /about promo |

Conventions: see `Playback.md` header. JwtBearer 401 = empty body + `WWW-Authenticate: Bearer`; 403 = empty body.

---

### `PUT /Films/{id}/promo`
- **Source:** `MyHub.VideoHosting.API/Controllers/FilmsPromoController.cs:24`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = AdminRoles)]` (`:23`), `AdminRoles = "admin,ADMIN"` (`:17`) — JWT role claim.
- **Route params:** `id` Guid (`{id:guid}`) — VideoMetadata id.
- **Body:** `SetPromoRequest` — `MyHub.VideoHosting.DTOs/About/PromoDtos.cs:7`

| name | type | required | notes |
|---|---|---|---|
| isPromo | bool | no (missing → `false` = unmark) | |

- **Behaviour** (`MyHub.VideoHosting.Services/AboutPromoService.cs:22-43`):
  - `isPromo:false` → remove promo row; always `Ok`, even for an unknown video (`:24-28`).
  - `isPromo:true` → refuse if the film has an active one-time price (`:33-34`) or is VR (`:36-37`; `MyHub.VideoHosting.Services/PromoEligibility.cs:29-30`); otherwise remove any Featured row and append to the promo list (`MyHub.VideoHosting.DAL/Repositories/AboutPromoRepository.cs:43-68`); idempotent.
- **Response:** 204 No Content.
- **Status codes:**

| code | condition | body |
|---|---|---|
| 204 | `Ok` (`:30`) | empty |
| 400 | empty/invalid body | ValidationProblemDetails |
| 400 | body null (`:26`) | plain string `Request body is required` (shadowed by the line above in practice) |
| 401/403 | JwtBearer | empty |
| 404 | `isPromo:true` and video not found (`:31`) | plain string `Video not found` |
| 409 | `PriceConflict` (`:32`) | plain string `This film has an active one-time price, so it cannot be an /about promo. Remove the price first.` |
| 409 | `FormatNotEligible` (`:33`) | plain string `This is a VR film, which can't play inline in the /about carousel, so it can't be an /about promo.` |
| 500 | unknown outcome (`:34`) | ProblemDetails |

- **Caching:** None set in code.
- **Example:**

```http
PUT /Films/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b/promo HTTP/1.1
Content-Type: application/json
Cookie: stac=eyJ...

{ "isPromo": true }
```
`HTTP/1.1 204 No Content`

#### Notes
- Making a film promo makes it publicly playable regardless of its access state (`MyHub.VideoHosting.Services/ContentAccessResolver.cs:37`).
- Promo and one-time price are mutually exclusive in both directions (see `FilmsAccess.md`, 409 `PromoConflict`).
