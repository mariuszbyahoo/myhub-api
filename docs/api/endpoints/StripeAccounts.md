# StripeAccounts

- **Controller:** `StripeAccountsController` (`MyHub.VideoHosting.API/Controllers/StripeAccountsController.cs:15`)
- **Route prefix:** `StripeAccounts` (`[Route("[controller]")]`, `:13`)
- **Class-level attributes:** `[Route("[controller]")]` (`:13`), `[ApiController]` (`:14`). No class-level `[Authorize]`; `IsSetUp` and `onboarding-link` carry their own admin `[Authorize]`.
- **CSRF:** `[RequireSpaOrigin]` on the class; it applies to the POST.

Stripe Connect onboarding helpers. Only meaningful in `PaymentMode.Connect` (see [StripeCheckout.md](StripeCheckout.md#paymentmode-handling) for the enum and how it is configured).

## Summary

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/StripeAccounts/IsSetUp` | roles `admin`/`ADMIN` (JwtBearer) | Connect onboarding status of this deploy's connected account |
| GET | `/StripeAccounts/OnboardingRefresh` | anonymous | Redirects to the SPA's onboarding-refresh route; creates nothing |
| POST | `/StripeAccounts/onboarding-link` | roles `admin`/`ADMIN` (JwtBearer) | Creates an onboarding link and returns its URL |

## Caching

None set in code.

---

### `GET /StripeAccounts/IsSetUp`
- **Source:** `MyHub.VideoHosting.API/Controllers/StripeAccountsController.cs:36`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]` (`:35`) — JwtBearer (token from `stac` cookie, else `Authorization: Bearer`; `MyHub.VideoHosting.API/Program.cs:462-470`).
- **Params / Body:** none.
- **PaymentMode handling:** if the active provider's mode is not `Connect` (i.e. `None` or `Standalone`), returns immediately `{ success: true, data: 2 (Connected), errorMessage: "" }` so admin UIs are not stuck on Connect onboarding (`:38-44`).
- **Connect-mode logic** (`:46-59`):
  1. Default result: `{ success: true, data: 0 (Disconnected), errorMessage: "account_missing" }`.
  2. If a connected account id is stored in the DB (`StripeConfig` table, `MyHub.VideoHosting.DAL/Repositories/ConnectAccountsRepository.cs:22-29`):
     - created less than 1 minute ago → `data: 3 (PendingSave)`, `errorMessage: "An account has been recently submitted, check at least one minute after creating"` (`:52-57`; age check at `ConnectAccountsRepository.cs:75-80`);
     - otherwise queries Stripe (`MyHub.VideoHosting.Infrastructure/Stripe/StripeOnboardingService.cs:30-67`): `Connected` when `card_payments` and `transfers` capabilities are `active` and `requirements.past_due` is empty; `Restricted` when those are active but something is past due, or when capabilities exist but details were not submitted; else `Disconnected`. If Stripe throws, `success` is still `true`, `data` = `Disconnected` and `errorMessage` = the Stripe message (`:35-39`).
- **Response:** `200` — `StripeResultDto<StripeConnectAccountStatus>` (`MyHub.VideoHosting.DTOs/Stripe/StripeResultDto.cs:9-21`)

| field | type | nullable | notes |
|---|---|---|---|
| `success` | boolean | no | Always `true` from this endpoint |
| `data` | integer enum `StripeConnectAccountStatus` | no (in practice) | **Number on the wire** (no `JsonStringEnumConverter` on the enum, `MyHub.VideoHosting.Contracts/Enums/StripeConnectAccountStatus.cs:9-15`): `0` = Disconnected, `1` = Restricted, `2` = Connected, `3` = PendingSave |
| `errorMessage` | string | no | `""`, `"account_missing"`, the PendingSave text, or a Stripe error message |

- **Status codes:** 200; 401 (no/invalid JwtBearer token, empty body); 403 (not admin, empty body); 500 on unhandled exception (Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`)).
- **Caching:** None set in code.
- **Example:**
```http
GET /StripeAccounts/IsSetUp HTTP/1.1
Host: api.example.com
Cookie: stac=<admin-jwt>
```
```json
{ "success": true, "data": 2, "errorMessage": "" }
```

### `GET /StripeAccounts/OnboardingRefresh`
- **Auth:** anonymous. It has no side effects: no Stripe call, no account, no link.
- **Response:** always `302 Found`, `Location: {ClientUrl}/admin/payments/onboarding-refresh`.
- **Why it exists:** onboarding links issued earlier may carry this address as their `refresh_url`. New links point at the SPA route directly (`AccountLinkBuilder.RefreshUrl`).

### `POST /StripeAccounts/onboarding-link`
- **Auth:** JwtBearer, roles `admin`/`ADMIN`, plus `Origin` and `X-CSRF: 1` (`[RequireSpaOrigin]`).
- **Body:** none.
- **Behaviour:** returns a new Stripe onboarding link for the stored connected account. If none is stored yet, it creates a Standard account and stores its id. `refresh_url = {ClientUrl}/admin/payments/onboarding-refresh`, `return_url = {ClientUrl}/stripeOnboardingReturn`.
- **Expired link:** Stripe sends the browser to `refresh_url` with a plain GET. The SPA route shows "Continue Stripe onboarding"; only its button calls this endpoint, then the browser goes to the returned `url`.
- **Status codes:** 200 `{ "url": "https://connect.stripe.com/..." }`; 401 no valid token; 403 not an admin, or `csrf_failed`; 409 `not_applicable` when `PaymentMode` is not `Connect`; 502 `stripe_integration` when Stripe fails.

## Quirks / bugs

- `IsSetUp` always reports `success: true`, even when the Stripe lookup failed.
