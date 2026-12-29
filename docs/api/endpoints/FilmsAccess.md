# FilmsAccess

- **Controller:** `FilmsAccessController` — `MyHub.VideoHosting.API/Controllers/FilmsAccessController.cs:17`
- **Route prefix:** `[Route("Films")]` → `/Films` (`FilmsAccessController.cs:15`). Shares the `/Films` prefix with `FeaturedController` and `FilmsPromoController`.
- **Class-level attributes:** `[ApiController]` (`:16`), `[Route("Films")]`. No class-level `[Authorize]`, no `[RestrictOrigin]`.

The **only** endpoint that changes a video's access state (`IsPublic`, `IncludedInSubscription`, `FreeForRegistered`, and activation of its one-time price). Admin tooling; a viewer-facing client normally only reads the resulting flags from `/Blobs/films`, `/Blobs/getMetadata`, `/Films/featured`.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| PUT | `/Films/{id}/access` | JwtBearer, roles `admin,ADMIN` | Set a video's access state (+ optional one-time price, free-for-registered) |

Conventions: see `Playback.md` header (System.Text.Json camelCase; `[ApiController]` ProblemDetails for argument-less error results; plain strings for `BadRequest("text")` etc.).

---

### `PUT /Films/{id}/access`
- **Source:** `MyHub.VideoHosting.API/Controllers/FilmsAccessController.cs:30`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]` (`:29`) — JwtBearer (`stac` cookie or `Authorization: Bearer`), the JWT must carry role claim `admin` or `ADMIN`. This checks the **JWT role claim**, unlike playback access which reads admin-ness from the DB.
- **Route params:**

| name | type | required | notes |
|---|---|---|---|
| id | Guid (`{id:guid}`) | yes | VideoMetadata id |

- **Body:** `SetAccessRequest` — `MyHub.VideoHosting.DTOs/Films/AccessState.cs:30`

| name | type | required | notes |
|---|---|---|---|
| state | `AccessState` — **string on the wire, names only** | no (see quirk) | `[JsonConverter(StrictAccessStateConverter)]` (`AccessState.cs:20`), `allowIntegerValues:false` (`:13`): numbers or unknown names fail deserialization → 400. Members: `Free`(0), `Subscribe`(1), `Vod`(2), `SubscribeOrVod`(3) (`:21-27`). Names are case-insensitive on read (`JsonStringEnumConverter` default). |
| oneTimePrice | `OneTimePriceInfo` \| null | conditional | `MyHub.VideoHosting.DTOs/Films/OneTimePriceInfo.cs:5`. Needed only when moving into `Vod`/`SubscribeOrVod` and no active price exists. |
| oneTimePrice.amount | long | — | minor units (e.g. grosze) (`OneTimePriceInfo.cs:8`) |
| oneTimePrice.currency | string | yes if object sent | ISO code, e.g. `"pln"` (`:10`). Non-nullable property → MVC implicit `[Required]` (Nullable enabled, `MyHub.VideoHosting.DTOs/MyHub.VideoHosting.DTOs.csproj:9`). |
| freeForRegistered | bool \| null | no | `null`/omitted leaves stored value unchanged (`AccessState.cs:41`; `MyHub.VideoHosting.DAL/Repositories/FilmsRepository.cs:137`) |

State → row mapping (`MyHub.VideoHosting.Services/AccessService.cs:40-42`):

| state | IsPublic | IncludedInSubscription | needs active one-time price |
|---|---|---|---|
| Free | true | false | no |
| Subscribe | false | true | no |
| Vod | false | false | yes |
| SubscribeOrVod | false | true | yes |

Service logic (`AccessService.SetAccessAsync`, `AccessService.cs:34-80`):
1. Video not found → `NotFound` (`:36-37`).
2. Needs price **and** video is an /about promo → `PromoConflict` (`:49-50`).
3. Needs price **and** no active price: price missing / `amount <= 0` / blank currency → `PriceRequired` (`:54-55`); below Stripe minimum (`StripeMinimumChargePolicy.IsBelowMinimum`, unknown currencies pass) → `PriceBelowStripeMinimum` (`:59-60`); no subscription-plan product configured → `PriceRequired` (`:61-63`); else create Stripe one-time price + `ContentPrice` mapping (`:65`).
4. Does not need price **and** has active price → deactivate local mapping, best-effort deactivate Stripe price (`:67-76`).
5. Write flags (`:78`) → `Ok`.

- **Response:** 204 No Content on success (`:38`).
- **Status codes:**

| code | condition | body |
|---|---|---|
| 204 | `Ok` | empty |
| 400 | body missing/empty, invalid JSON, numeric or unknown `state`, `oneTimePrice` without `currency` | ValidationProblemDetails (automatic `[ApiController]` model validation) |
| 400 | body deserialized to `null` (`:32`) | plain string `Request body is required` (practically unreachable: the implicit-required check on the non-nullable parameter fires first) |
| 400 | `PriceRequired` (`:40`) | plain string `This state requires a one-time price (amount + currency), and payments must be configured.` |
| 400 | `PriceBelowStripeMinimum` (`:44-48`) | JSON `{ "code": "price-below-stripe-minimum", "message": "Stripe will not charge less than 2.00 PLN, …" }` (`MyHub.VideoHosting.Contracts/Payments/StripeMinimumChargePolicy.cs:28, 128-134`) |
| 400 | any exception (e.g. Stripe error) (`:52-57`) | plain string `Could not apply the access change: {exception message}` |
| 401 | no/invalid JWT | empty body, `WWW-Authenticate: Bearer` (JwtBearer challenge) |
| 403 | JWT lacks role `admin`/`ADMIN` | empty body (JwtBearer forbid) |
| 404 | `NotFound` (`:39`) | plain string `Video not found` |
| 404 | `{id}` not a GUID | empty (route constraint) |
| 409 | `PromoConflict` (`:41`) | plain string `This film is an /about promo, so it cannot be given a one-time price. Unmark it as promo first.` |
| 500 | unknown outcome (`:49`) | ProblemDetails |

- **Caching:** None set in code.
- **Example:**

```http
PUT /Films/3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b/access HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
Content-Type: application/json

{ "state": "SubscribeOrVod", "oneTimePrice": { "amount": 2999, "currency": "pln" }, "freeForRegistered": false }
```
`HTTP/1.1 204 No Content`

#### Notes / quirks
- **Omitting `state` silently means `Free`.** `State` is a non-nullable enum (`AccessState.cs:32`) with no `[Required]`; a body like `{}` or `{"freeForRegistered":true}` deserializes to `State = Free` (value 0) and makes the video public.
- **An existing price cannot be changed here.** If the video already has an active price and the target state needs one, the supplied `oneTimePrice` is ignored (`AccessService.cs:52` only creates when `!hasActivePrice`). To reprice: switch to a priceless state (deactivates), then back with the new price.
- `PriceRequired` is also returned when payments are not configured (no Stripe subscription product, `:61-63`).
- `Free` combined with `freeForRegistered:true` is accepted; `FreeForRegistered` is irrelevant while `IsPublic` is true (resolver rule 1 wins, see `Playback.md`).
- Exception messages are echoed to the client in the 400 body (`:56`).
