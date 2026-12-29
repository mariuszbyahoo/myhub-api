# StripeCheckout

- **Controller:** `StripeCheckoutController` (`MyHub.VideoHosting.API/Controllers/StripeCheckoutController.cs:26`)
- **Route prefix:** `StripeCheckout` (`[Route("[controller]")]`, `:18`)
- **Class-level attributes:** `[Route("[controller]")]` (`:18`), `[ApiController]` (`:19`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (`:25`). No action-level `[Authorize]`/`[AllowAnonymous]`, so **every action requires a valid JwtBearer token** (any role).
- **[RestrictOrigin]:** not used.

Credential: JwtBearer reads the `stac` cookie when present, else `Authorization: Bearer` (`MyHub.VideoHosting.API/Program.cs:462-470`). The user is identified by the validated `ClaimTypes.Email` claim (`StripeCheckoutController.cs:62`, `:148`), which is minted upper-cased (`MyHub.VideoHosting.Services/OAuth/JwtGenerator.cs:27`).

## Summary

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/StripeCheckout/CreateSession` | authenticated (JwtBearer) | Start a subscription checkout (or the 14-day cooling-off pre-payment); returns Stripe Checkout URL |
| POST | `/StripeCheckout/CreateContentSession` | authenticated (JwtBearer) | Start a one-time content (video/collection) purchase checkout |
| GET | `/StripeCheckout/Status?sessionId=` | authenticated (JwtBearer) | Whether a Checkout Session is paid |

## PaymentMode handling

- `PaymentMode` enum (`MyHub.VideoHosting.Contracts/Payments/PaymentMode.cs:8-16`): `None = 0` (payments disabled), `Connect = 1` (Stripe Connect, per-creator connected account + platform fee), `Standalone = 2` (deploy owner's own Stripe account, no platform fee). There is **no** `Subscription`/`OneTime` mode value; subscription vs one-time is a per-endpoint choice, not a mode.
- Selected from config key `PaymentMode` (case-insensitive enum parse); unparseable/absent → `None` (`MyHub.VideoHosting.Infrastructure/ServiceCollectionExtension/ServiceCollectionExtension.cs:28-29`). Non-`None` modes require a Stripe secret key in config or startup throws (`:53-56`). The active `IPaymentProvider` is resolved by mode (`:79-88`): `NullPaymentProvider` (`IsEnabled = false`, `MyHub.VideoHosting.Infrastructure/Payments/NullPaymentProvider.cs:22-24`), `StripeConnectPaymentProvider`, `StripeStandalonePaymentProvider` (both `IsEnabled = true`, `MyHub.VideoHosting.Infrastructure/Payments/StripePaymentProviderBase.cs:53`).
- `ICheckoutService.PaymentsEnabled` = active provider's `IsEnabled` (`MyHub.VideoHosting.Infrastructure/Stripe/CheckoutService.cs:29`).
- **Gate:** each of the three actions returns **503** `"Payments are not enabled for this deployment"` (plain string) as its first step when `PaymentsEnabled` is false, i.e. in `PaymentMode.None` (`StripeCheckoutController.cs:57-58`, `:142-143`, `:188-189`). Note the gate runs **after** authentication: an anonymous caller still gets 401 first.
- Clients can learn the switch up front from the anonymous `GET /Settings/public` → `paymentsEnabled` (`MyHub.VideoHosting.API/Controllers/SettingsController.cs:49-50`, `:65`). The mode itself (Connect vs Standalone) is deliberately not exposed (`MyHub.VideoHosting.DTOs/Settings/PublicConfigModel.cs:39-42`).
- **Connect without a connected account:** session creation returns an empty string instead of failing (`StripePaymentProviderBase.cs:154-158`, `:260-264`; `CanCreateSession` at `MyHub.VideoHosting.Infrastructure/Payments/StripeConnectPaymentProvider.cs:43-51`), so the endpoint answers **200 with `destinationUrl: ""`**. Clients must treat an empty URL as a failure.
- Platform application fee (Connect only): `NettApplicationFee` config (default `0.1`) × 1.23 (hard-coded Polish VAT) (`ServiceCollectionExtension.cs:68-71`; `StripePaymentProviderBase.cs:151`, `:184-191`, `:239-243`, `:294-303`).

## Return URLs

Stripe redirects back to config `ClientUrl`, not to the calling client: success `{ClientUrl}/success?sessionId={CHECKOUT_SESSION_ID}` (subscription, declined cooling-off), `{ClientUrl}/ordersuccess?sessionId={CHECKOUT_SESSION_ID}` (cooling-off pre-payment and one-time content), cancel `{ClientUrl}/cancel` (`StripePaymentProviderBase.cs:47`, `:165-182`, `:198`, `:236`, `:267`, `:278`). A new client on another domain cannot choose its own return URLs through this API.

## Common error shapes

- Model-validation 400: `application/problem+json` (`[ApiController]`, `:19`). The API project has `<Nullable>enable</Nullable>` (`MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj:8`), so non-nullable `string` properties are implicitly required (ASP.NET Core default).
- `BadRequest("...")`, `StatusCode(n, "...")`, `Conflict("...")`, `new ObjectResult("...")`: string body (`text/plain`, or a JSON string literal when `Accept: application/json`).
- Each action catches `StripeException` → **400** and any other `Exception` → **500**, both with a fixed string body plus the request trace id: `"The payment provider could not process the request. Trace id: <traceId>"` / `"An unexpected error occurred. Trace id: <traceId>"` (KAN-149, `StripeCheckoutController.StripeError` / `UnexpectedError`). The exception (Stripe message, stack) is logged server-side with the same trace id and is never returned. These endpoints do **not** use the global Production exception handler.
- 401 from JwtBearer: empty body.

## Caching

None set in code for any action.

---

### `POST /StripeCheckout/CreateSession`
- **Source:** `MyHub.VideoHosting.API/Controllers/StripeCheckoutController.cs:55`
- **Auth:** authenticated (JwtBearer), class-level.
- **Body:** `StripeCreateSessionRequestDto` (`MyHub.VideoHosting.API/DTOs/StripeCreateSessionRequestDto.cs:5-16`)

| name | type | required | notes |
|---|---|---|---|
| `priceId` | string | yes (implicitly required; also checked at `:71`) | Stripe price id of the recurring subscription price |
| `hasDeclinedCoolingOffPeriod` | boolean | no (default `false`) | `true` → immediate Stripe subscription checkout; `false` → one-off payment of the price amount (14-day cooling-off flow), see below |
| `address` | `InvoiceAddressDto` | declared nullable, but **required in practice** for users with no subscription (dereferenced at `:88`; null → NullReferenceException → 500 with the exception message) | Upserted as the user's invoice address before checkout |

`address` = `InvoiceAddressDto` (`MyHub.VideoHosting.DTOs/InvoiceAddressDto.cs:9-33`) extends `AddressDto` (`MyHub.VideoHosting.DTOs/AddressDto.cs:10-34`). The DTOs project also has nullable enabled, so every non-nullable `string` below is implicitly required by model validation when `address` is present:

| name | type | required | notes |
|---|---|---|---|
| `id` | GUID | no | Address id passed to upsert |
| `userId` | string | yes (implicit) | Ignored — overwritten with the caller's user id (`StripeCheckoutController.cs:91`), but must be non-empty to pass validation |
| `firstName` | string | yes (implicit) | Regex `^[A-Za-z\sążźśćęłóńĄŻŹŚĆĘŁÓŃ]{3,}$` (`AddressDto.cs:12`) |
| `lastName` | string | yes (implicit) | Same regex (`:15`) |
| `street` | string | yes (`[Required]`) | 3–100 chars (`:18-20`) |
| `houseNo` | string | yes (implicit) | Regex `^[0-9]+[A-Za-z]?\/?[0-9]*[A-Za-z]?$` (`:22`) |
| `appartmentNo` | integer | no | Regex `^(?!0+$)\d+$` (`:25-26`) |
| `postCode` | string | yes (implicit) | Polish format `^\d{2}-\d{3}$` (`:28`) |
| `city` | string | yes (implicit) | Same letters regex as names (`:31`) |
| `country` | string | yes (implicit) | Ignored — overwritten with `"Polska"` (`StripeCheckoutController.cs:88`) |

- **Decision table** (`:65-120`), using: `datesActive` = local `SubscriptionStartDateUTC < now < SubscriptionEndDateUTC` (`:69`); `userHasSubscription` = provider reports an active Stripe subscription (`:70`); `cooling` = user has a scheduled Hangfire subscription job (`:72`):

| datesActive | userHasSubscription | cooling | Result |
|---|---|---|---|
| true | true | false | 409 `"User already has an active subscription"` (`:76-79`) |
| false | false | true | 423 `"User has a future scheduled subscription"` (`:81-84`) |
| false | false | false | Upsert address; create checkout; 200 `{ destinationUrl }` (`:86-101`) |
| false | true | any | Reconcile local dates from Stripe: success → 409 `"User already has an active subscription"`; failure → 400 `"Stripe reports an active subscription for {email} but the billing period could not be reconciled; please investigate."` (`:107-116`) |
| other | | | 400 `"Some edge case occured, please investigate"` (`:117-120`) |

- **Checkout created** (`StripePaymentProviderBase.cs:146-249`):
  - `hasDeclinedCoolingOffPeriod = true` → Stripe Checkout `mode=subscription` with the price as line item; success → `{ClientUrl}/success?sessionId=...`.
  - `hasDeclinedCoolingOffPeriod = false` → Stripe Checkout `mode=payment`, card only, an ad-hoc line item for the price's amount/currency named "Order for subscription with 14 days cooling off period", `setup_future_usage=off_session`; success → `{ClientUrl}/ordersuccess?sessionId=...`. The actual subscription is created later by other code ([UNVERIFIED] here — the deferred subscription/Hangfire path lives outside this controller).
- **Response:** `200` — `StripeCreateSessionResponseDto` (`MyHub.VideoHosting.API/DTOs/StripeCreateSessionResponseDto.cs:3-11`)

| field | type | nullable | notes |
|---|---|---|---|
| `destinationUrl` | string | no | Stripe-hosted Checkout URL to redirect the browser to. Empty string when the Connect provider has no connected account (see PaymentMode handling). |

- **Status codes:**
  - 200 — checkout URL.
  - 400 — ProblemDetails (validation: missing `priceId`, invalid address fields, empty body); `"PriceId is required"` (whitespace-only `priceId`, `:71`); `"Invalid access token used, log in again"` when the token has no email claim (`:122`); `"New address for user: {email} has not been added, result of upsert operation was different than 1"` (`:94-97`); reconciliation/edge-case strings above; Stripe error message (`StripeException`, `:124-128`).
  - 401 — no/invalid/expired JwtBearer token (empty body).
  - 409 — already subscribed.
  - 423 — future scheduled subscription (cooling-off period).
  - 500 — string body with the exception message, e.g. `"User with email {email} has no StripeCustomerID set!"` when the user is unknown or has no Stripe customer id (`:67`), or a NullReferenceException message when `address` is omitted.
  - 503 — `"Payments are not enabled for this deployment"` (`PaymentMode.None`).
- **Caching:** None set in code.
- **Example:**
```http
POST /StripeCheckout/CreateSession HTTP/1.1
Host: api.example.com
Content-Type: application/json
Accept: application/json
Cookie: stac=<jwt>

{
  "priceId": "price_123example",
  "hasDeclinedCoolingOffPeriod": true,
  "address": {
    "id": "00000000-0000-0000-0000-000000000000",
    "userId": "ignored",
    "firstName": "Jan",
    "lastName": "Kowalski",
    "street": "Prosta",
    "houseNo": "12A",
    "appartmentNo": 4,
    "postCode": "00-123",
    "city": "Warszawa",
    "country": "PL"
  }
}
```
```json
{ "destinationUrl": "https://checkout.stripe.com/c/pay/cs_test_example" }
```
- **Notes:** The address upsert happens before Stripe is called; a later Stripe failure leaves the address saved.

### `POST /StripeCheckout/CreateContentSession`
- **Source:** `StripeCheckoutController.cs:140`
- **Auth:** authenticated (JwtBearer), class-level.
- **Body:** `ContentCheckoutRequestDto` (`MyHub.VideoHosting.API/DTOs/ContentCheckoutRequestDto.cs:4-16`)

| name | type | required | notes |
|---|---|---|---|
| `priceId` | string | yes (implicitly required; whitespace also rejected at `:146`) | Stripe one-time price id mapped to a `ContentPrice` (video or collection) |
| `waiverAccepted` | boolean | no (default `false`) | Buyer consented to immediate delivery / waived withdrawal right; when `true` added as checkout session metadata (`StripePaymentProviderBase.cs:285-292`) |

- **Behaviour:** independent of subscription state — no subscription/cooling-off checks (`:136-138`). Looks the price up live in Stripe; if missing/inactive, deactivates the local `ContentPrice` and refuses (`:160-166`). Otherwise creates Stripe Checkout `mode=payment`, card only, single line item = the price, success → `{ClientUrl}/ordersuccess?sessionId=...` (`StripePaymentProviderBase.cs:256-307`). The entitlement is granted asynchronously by the webhook consumer on `checkout.session.completed` (`:136-138`), not by this call.
- **Response:** `200` — `StripeCreateSessionResponseDto` (`destinationUrl`, as above).
- **Status codes:**
  - 200 — checkout URL (possibly empty string in Connect mode without a connected account).
  - 400 — ProblemDetails (missing `priceId`/empty body); `"PriceId is required"` (`:146`); `"Invalid access token used, log in again"` (`:171`); Stripe error message (e.g. unknown price id → `StripeException`, `:173-177`).
  - 401 — JwtBearer.
  - 409 — `"This price is no longer available."` (`:165`).
  - 500 — exception message string, e.g. `"User with email {email} has no StripeCustomerID set!"` (`:153`).
  - 503 — payments disabled.
- **Caching:** None set in code.
- **Example:**
```http
POST /StripeCheckout/CreateContentSession HTTP/1.1
Host: api.example.com
Content-Type: application/json
Cookie: stac=<jwt>

{ "priceId": "price_456example", "waiverAccepted": true }
```
```json
{ "destinationUrl": "https://checkout.stripe.com/c/pay/cs_test_example2" }
```
- **Notes:** Nothing stops a user from buying content they already have access to (no entitlement/subscription check here).

### `GET /StripeCheckout/Status`
- **Source:** `StripeCheckoutController.cs:186`
- **Auth:** authenticated (JwtBearer), class-level.
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| `sessionId` | string | yes (non-nullable → implicitly required; missing → 400 ProblemDetails) | Stripe Checkout Session id (the `{CHECKOUT_SESSION_ID}` placed in the success URL) |

- **Response:** `200` — JSON boolean: `true` iff the session's `payment_status == "paid"` (`StripePaymentProviderBase.cs:309-317`).
- **Status codes:**
  - 200 — `true`/`false`.
  - 400 — ProblemDetails (missing `sessionId`); Stripe error message (e.g. unknown session) (`:195-199`).
  - 401 — JwtBearer.
  - 500 — exception message string (`:200-204`).
  - 503 — payments disabled.
- **Caching:** None set in code.
- **Example:**
```http
GET /StripeCheckout/Status?sessionId=cs_test_example HTTP/1.1
Host: api.example.com
Cookie: stac=<jwt>
```
```json
true
```
- **Notes:** No ownership check — any authenticated user can query any session id's paid status. `true` means Stripe captured payment; it does not mean the webhook has already granted access.

## Quirks / bugs

- `address` is nullable in the DTO but dereferenced unconditionally in the "no subscription" branch → 500 with a NullReferenceException message (`StripeCheckoutController.cs:88`).
- `address.userId` and `address.country` must be sent to pass implicit `[Required]` validation, yet both are overwritten server-side (`:88`, `:91`).
- Connect mode without a connected account returns 200 with an empty `destinationUrl` (`StripePaymentProviderBase.cs:154-158`, `:260-264`).
- Success/cancel URLs are built from the raw `ClientUrl` config value (`StripePaymentProviderBase.cs:47`), while CORS treats the same key as a comma/semicolon-separated origin list (`Program.cs:141-142`). If several origins are configured, the Stripe return URLs would be malformed. [UNVERIFIED in a running deploy]
- `Status` does not verify that the session belongs to the caller.
