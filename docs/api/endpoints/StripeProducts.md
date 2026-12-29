# StripeProducts

- **Controller:** `StripeProductsController` (`MyHub.VideoHosting.API/Controllers/StripeProductsController.cs:19`)
- **Route prefix:** `StripeProducts` (`[Route("[controller]")]`, `:17`)
- **Class-level attributes:** `[Route("[controller]")]` (`:17`), `[ApiController]` (`:18`). **No class-level `[Authorize]`** — actions without their own `[Authorize]` are anonymous.
- **[RestrictOrigin]:** not used.

Admin actions use `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "ADMIN,admin")]` (JwtBearer reading the `stac` cookie, else `Authorization: Bearer`; `MyHub.VideoHosting.API/Program.cs:462-470`). Admin tokens carry the role `admin` (`MyHub.VideoHosting.API/Controllers/AuthController.cs:311-312`).

## Summary

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/StripeProducts/HasAnyProduct` | anonymous | Whether a subscription plan exists locally |
| POST | `/StripeProducts/UpsertSubscriptionPlan` | role `ADMIN`/`admin` (JwtBearer) | Create/update the single Stripe product (subscription plan) |
| DELETE | `/StripeProducts/DeleteSubscriptionPlan?stripeProductId=` | role `ADMIN`/`admin` (JwtBearer) | Delete the Stripe product and local plan |
| GET | `/StripeProducts/FetchSubscriptionPlan` | anonymous | The plan with its active recurring prices |
| POST | `/StripeProducts/CreateStripePrice` | role `ADMIN`/`admin` (JwtBearer) | Create a monthly recurring price, or a one-time content price |
| GET | `/StripeProducts/GetAllPrices?productId=` | anonymous | All active prices (recurring and one-time) of a product |
| PUT | `/StripeProducts/TogglePriceState?priceId=` | role `ADMIN`/`admin` (JwtBearer) | Flip a price active ⇄ inactive |

## PaymentMode gating

`PaymentsDisabled()` returns **503** `"Payments are not enabled for this deployment"` (plain string) when `ICheckoutService.PaymentsEnabled` is false, i.e. `PaymentMode.None` (`StripeProductsController.cs:36-39`; `MyHub.VideoHosting.Infrastructure/Stripe/CheckoutService.cs:29`). It is called **only** by the four admin write actions (`:53`, `:64`, `:93`, `:138`). The anonymous reads are **not** gated:
- `HasAnyProduct` is DB-only and works in every mode.
- `FetchSubscriptionPlan` calls Stripe only when a local plan row exists (`:74-81`); `GetAllPrices` always calls Stripe (`:128`). In `PaymentMode.None` the Stripe key defaults to empty (`MyHub.VideoHosting.Infrastructure/ServiceCollectionExtension/ServiceCollectionExtension.cs:49`), so such calls would fail with an unhandled exception → 500. [UNVERIFIED: exact Stripe SDK exception for an empty key not exercised]

See [StripeCheckout.md](StripeCheckout.md#paymentmode-handling) for the `PaymentMode` enum and provider selection.

**Connected account routing:** every Stripe call in `StripeProductsService` except `DeleteStripeProduct` sends `StripeAccount = <connected account id>` whenever a connected account id is stored in the DB, regardless of `PaymentMode` (`MyHub.VideoHosting.Infrastructure/Stripe/StripeProductsService.cs:229-238`).

## Common error shapes

- 400 model validation → `application/problem+json` (`[ApiController]`). `<Nullable>enable</Nullable>` in the API project (`MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj:8`) makes non-nullable `string` DTO properties and non-nullable `string` query parameters implicitly required (ASP.NET Core default), so most explicit "cannot be empty" string checks below are only reached for whitespace values.
- `BadRequest("...")`: string body (`text/plain`, or JSON string literal when `Accept: application/json`).
- No try/catch except the one-time branch of `CreateStripePrice`; `StripeException` and other errors surface as unhandled 500 (Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`); Development: developer exception page).
- JwtBearer 401/403: empty body.

## Wire types

`PriceDto` (`MyHub.VideoHosting.DTOs/Stripe/PriceDto.cs:9-27`):

| field | type | nullable | notes |
|---|---|---|---|
| `id` | string | no | Stripe price id |
| `isActive` | boolean | no | |
| `productId` | string | no | Stripe product id |
| `currency` | string | no | ISO code, lower-case as returned by Stripe |
| `unitAmount` | integer (int64) | yes | Minor units |
| `recurringInterval` | string | no | `"month"` for recurring prices; `""` for one-time prices (`StripeProductsService.cs:116`, `:149`, `:224`) |

`SubscriptionPlanDto` (`MyHub.VideoHosting.DTOs/Stripe/SubscriptionPlanDto.cs:9-22`):

| field | type | nullable | notes |
|---|---|---|---|
| `id` | string | no | Stripe product id |
| `name` | string | no | |
| `description` | string | no | |
| `prices` | `PriceDto[]` | no | Defaults to `[]` |

## Caching

None set in code for any action.

---

### `GET /StripeProducts/HasAnyProduct`
- **Source:** `MyHub.VideoHosting.API/Controllers/StripeProductsController.cs:44`
- **Auth:** anonymous (no `[Authorize]`).
- **Params / Body:** none.
- **Response:** `200` — JSON boolean: any row in the local `SubscriptionPlans` table (`MyHub.VideoHosting.DAL/Repositories/SubscriptionPlanRepository.cs:59-62`).
- **Status codes:** 200; 500 on unhandled exception.
- **Caching:** None set in code.
- **Example:** `GET /StripeProducts/HasAnyProduct` → `true`

### `POST /StripeProducts/UpsertSubscriptionPlan`
- **Source:** `StripeProductsController.cs:51`
- **Auth:** roles `ADMIN,admin`, JwtBearer (`:50`).
- **Body:** `StripeProductCreationDto` (`MyHub.VideoHosting.API/DTOs/StripeProductCreationDto.cs:3-7`)

| name | type | required | notes |
|---|---|---|---|
| `name` | string | yes (implicit) | Also checked `IsNullOrEmpty` (`:54`) |
| `description` | string | yes (implicit) | Also checked `IsNullOrWhiteSpace` (`:55`) |

- **Behaviour:** if a local plan exists, updates that Stripe product (sets `active=true`, name, description); otherwise creates a new Stripe product (`type=service`); then upserts the local plan row (`StripeProductsService.cs:33-67`). Only one plan is supported (`FetchSubscriptionPlan` returns the first row, `MyHub.VideoHosting.Services/Subscriptions/SubscriptionPlanService.cs:33-38`).
- **Response:** `200` — `SubscriptionPlanDto` with `prices: []`.
- **Status codes:** 200; 400 `"Name cannot be empty string"` / `"Description cannot be an empty string"` (strings) or ProblemDetails; 401; 403; 500 (Stripe/DB errors unhandled); 503 payments disabled.
- **Caching:** None set in code.
- **Example:**
```http
POST /StripeProducts/UpsertSubscriptionPlan HTTP/1.1
Host: api.example.com
Content-Type: application/json
Cookie: stac=<admin-jwt>

{ "name": "Monthly access", "description": "Full catalogue access" }
```
```json
{ "id": "prod_example", "name": "Monthly access", "description": "Full catalogue access", "prices": [] }
```

### `DELETE /StripeProducts/DeleteSubscriptionPlan`
- **Source:** `StripeProductsController.cs:62`
- **Auth:** roles `ADMIN,admin`, JwtBearer (`:61`).
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| `stripeProductId` | string | yes (implicit; bound from query by `[ApiController]` inference) | Stripe product id |

- **Behaviour:** deletes the Stripe product (`StripeProductsService.cs:69-75`), then the local plan row (`SubscriptionPlanRepository.cs:42-47`).
- **Response:** `204 No Content`.
- **Status codes:** 204; 400 ProblemDetails (missing id); 401; 403; 500 (unhandled: Stripe errors; or local row missing → `Remove(null)` throws, `SubscriptionPlanRepository.cs:44-45`); 503.
- **Caching:** None set in code.
- **Example:** `DELETE /StripeProducts/DeleteSubscriptionPlan?stripeProductId=prod_example` → `204`
- **Notes / bugs:** `DeleteStripeProduct` does not pass the connected-account `RequestOptions` (`StripeProductsService.cs:73-74`), unlike every other call, so in Connect mode it targets the platform account rather than the connected account where the product was created. Stripe itself refuses to delete products that have prices [UNVERIFIED: Stripe API behaviour, not in this repo], which would surface as 500.

### `GET /StripeProducts/FetchSubscriptionPlan`
- **Source:** `StripeProductsController.cs:71`
- **Auth:** anonymous.
- **Params / Body:** none.
- **Behaviour:** reads the first local plan; if present, fills `prices` from Stripe (`active=true`, limit 100, `StripeProductsService.cs:196-227`) and keeps only active prices with a non-empty `recurringInterval` — i.e. subscription prices; one-time content prices on the same product are excluded (`:76-80`).
- **Response:** `200` — `SubscriptionPlanDto`. When no plan exists, the action returns `Ok(null)`, which ASP.NET Core's default `HttpNoContentOutputFormatter` turns into **204 No Content** with an empty body (framework default; no override in code).
- **Status codes:** 200; 204 (no plan); 500 (Stripe errors unhandled; also in `PaymentMode.None` when a plan row exists).
- **Caching:** None set in code.
- **Example:**
```json
{
  "id": "prod_example",
  "name": "Monthly access",
  "description": "Full catalogue access",
  "prices": [
    { "id": "price_123example", "isActive": true, "productId": "prod_example", "currency": "pln", "unitAmount": 2999, "recurringInterval": "month" }
  ]
}
```

### `POST /StripeProducts/CreateStripePrice`
- **Source:** `StripeProductsController.cs:91`
- **Auth:** roles `ADMIN,admin`, JwtBearer (`:90`).
- **Body:** `StripePriceCreationDto` (`MyHub.VideoHosting.API/DTOs/StripePriceCreationDto.cs:6-20`)

| name | type | required | notes |
|---|---|---|---|
| `stripeProductId` | string | yes (implicit; whitespace → `"StripeProductId cannot be empty"`, `:94`) | |
| `currencyCode` | string | yes (implicit) | Must be exactly 3 chars (`:96`) |
| `unitAmount` | integer (int32) | yes in practice | Minor units; must be > 0 (`:95`) and not below Stripe's per-currency minimum (`:100-105`) |
| `oneTime` | boolean | no (default `false`) | `false` → monthly recurring price; `true` → one-time content price |
| `targetType` | integer enum `ContentTargetType` | when `oneTime` | **Number on the wire** (no `JsonStringEnumConverter`): `0` = Video, `1` = Collection (`MyHub.VideoHosting.Contracts/Enums/ContentTargetType.cs:7-11`) |
| `targetId` | GUID | when `oneTime` | Video or collection id; `Guid.Empty` → 400 (`:109`) |

- **Behaviour:**
  - Minimum-charge check (both shapes): table of Stripe minimums in `MyHub.VideoHosting.Contracts/Payments/StripeMinimumChargePolicy.cs:60-94` (e.g. PLN 200, EUR 50, USD 50 minor units); unknown currency passes (`:117-121`).
  - `oneTime = false`: creates an active monthly recurring price (`StripeProductsService.cs:96-118`).
  - `oneTime = true`: refuses if an active `ContentPrice` already exists for the target; else creates a Stripe price without `recurring` and stores a `ContentPrice` mapping (price id, target, amount, currency) (`StripeProductsService.cs:123-150`). No check that `targetId` refers to an existing video/collection.
- **Response:** `200` — `PriceDto` (`recurringInterval` = `"month"` or `""`).
- **Status codes:**
  - 200 — created.
  - 400 — strings: `"StripeProductId cannot be empty"`, `"Amount has to be greater than 0"`, `"Currency Code has to be three letter long : https://stripe.com/docs/currencies"`, `"TargetId is required for a one-time content price"`, `"An active one-time price already exists for this target; deactivate it before adding another."` (`InvalidOperationException` caught, `:115-118`); object `{ "code": "price-below-stripe-minimum", "message": "Stripe will not charge less than 2.00 PLN, ..." }` (`:101-105`; message from `StripeMinimumChargePolicy.cs:128-134`); ProblemDetails for model-validation failures.
  - 401 / 403 — auth.
  - 500 — unhandled (Stripe errors, DB errors).
  - 503 — payments disabled.
- **Caching:** None set in code.
- **Example:**
```http
POST /StripeProducts/CreateStripePrice HTTP/1.1
Host: api.example.com
Content-Type: application/json
Cookie: stac=<admin-jwt>

{ "stripeProductId": "prod_example", "currencyCode": "pln", "unitAmount": 1999, "oneTime": true, "targetType": 0, "targetId": "3f2b8c1e-0d5a-4c7e-9a51-2b7e6d1c9f00" }
```
```json
{ "id": "price_456example", "isActive": true, "productId": "prod_example", "currency": "pln", "unitAmount": 1999, "recurringInterval": "" }
```

### `GET /StripeProducts/GetAllPrices`
- **Source:** `StripeProductsController.cs:125`
- **Auth:** anonymous.
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| `productId` | string | yes (implicit → ProblemDetails if missing; `"productId is required"` string for whitespace, `:127`) | Stripe product id |

- **Response:** `200` — `PriceDto[]`, active only (`:128-130`), **including one-time content prices** (unlike `FetchSubscriptionPlan`). Max 100 (single Stripe page, `StripeProductsService.cs:205-210`).
- **Status codes:** 200; 400; 500 (Stripe errors unhandled, including `PaymentMode.None`).
- **Caching:** None set in code.
- **Example:** `GET /StripeProducts/GetAllPrices?productId=prod_example` → `[ { "id": "price_123example", "isActive": true, "productId": "prod_example", "currency": "pln", "unitAmount": 2999, "recurringInterval": "month" } ]`

### `PUT /StripeProducts/TogglePriceState`
- **Source:** `StripeProductsController.cs:136`
- **Auth:** roles `ADMIN,admin`, JwtBearer (`:135`).
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| `priceId` | string | yes (implicit; whitespace → `"PriceId cannot be empty"`, `:139`) | Stripe price id |

- **Behaviour:** reads the price and sets `active = !active` (`StripeProductsService.cs:152-167`).
- **Response:** `200` — updated `PriceDto`.
- **Status codes:** 200; 400; 401; 403; 500 (Stripe errors unhandled); 503.
- **Caching:** None set in code.
- **Example:** `PUT /StripeProducts/TogglePriceState?priceId=price_123example` → `{ "id": "price_123example", "isActive": false, "productId": "prod_example", "currency": "pln", "unitAmount": 2999, "recurringInterval": "month" }`
- **Notes:** Toggling a one-time content price here does **not** update the local `ContentPrice.Active` flag; the local row is only deactivated lazily at buy time by `POST /StripeCheckout/CreateContentSession` (`MyHub.VideoHosting.API/Controllers/StripeCheckoutController.cs:160-166`). Reactivation is never mirrored locally by this endpoint.

## Quirks / bugs

- Anonymous reads (`FetchSubscriptionPlan`, `GetAllPrices`) are not gated by `PaymentMode` and hit Stripe (`StripeProductsController.cs:71-83`, `:125-131`).
- `DeleteSubscriptionPlan` deletes on Stripe without connected-account options (`StripeProductsService.cs:73-74`) and throws if the local row is missing (`SubscriptionPlanRepository.cs:44-45`).
- `FetchSubscriptionPlan` returns 204 (not 200 `null`/404) when no plan exists.
- Role check uses literal roles `ADMIN,admin` rather than the `Admin` policy used by newer controllers (functionally equivalent for tokens minted with `admin`).
