# Users endpoints (admin user list and exports; caller's subscription and order cancellation)

- **Controller:** `UsersController` — `MyHub.VideoHosting.API/Controllers/UsersController.cs:24`
- **Route prefix:** `/users` (`[Route("[controller]")]`, UsersController.cs:22; case-insensitive. Action segments are PascalCase in code, e.g. `/Users/IsASubscriber`.)
- **Class-level attributes:** `[ApiController]` (:23). There is no class-level `[Authorize]`; every action has its own, and all of them use the **JwtBearer (`stac`)** scheme.
- **[RestrictOrigin]:** not used.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/users` | role `admin` (JwtBearer) | Paged, searchable user list |
| GET | `/users/IsASubscriber` | authenticated (JwtBearer) | Whether the caller currently has an active subscription |
| GET | `/users/SubscriptionDates` | authenticated (JwtBearer) | The caller's subscription start and end dates |
| POST | `/users/OrderCancellation` | authenticated (JwtBearer) | Withdraw from a one-time purchase (with `entitlementId`) or cancel a pending cooling-off subscription order (without one); refunds |
| POST | `/users/SubscriptionCancellation` | role `subscriber` (JwtBearer) | Cancel the caller's Stripe subscription |
| GET | `/users/GetAllUsersExcel` | role `admin` (JwtBearer) | Download all users as `.xlsx` |
| GET | `/users/GetAllUsersJson` | role `admin` (JwtBearer) | Download all users as a `.json` file |

Implicit auth failures: missing, invalid or expired `stac` → **401** with an empty body. Authenticated without the required role → **403** with an empty body. Role values in the token are exactly `admin`, `subscriber` or `nonsubscriber`, decided when the token is minted (see Auth.md, "Role in the token").

The caller id is the JWT `nameid` claim (upper-case GUID). The repositories compare it case-insensitively.

### Shared DTO: `MyHubUserDto`
`MyHub.VideoHosting.DTOs/OAuth/MyHubUserDto.cs:4-42`

| field | type | nullable | notes |
|---|---|---|---|
| `id` | GUID | no | |
| `userEmail` | string | no | In `GET /users`: `AspNetUsers.Email` as stored (`MyHub.VideoHosting.Services/IdP/MyHubUserManager.cs:84`) |
| `role` | string | no | **Comma-joined** Identity role names, e.g. `"admin"` or `"nonsubscriber"` or `"admin,nonsubscriber"` (MyHubUserManager.cs:83) |
| `isActive` | boolean | no | `EmailConfirmed`. It is **not** a subscription flag (MyHubUserManager.cs:84). |
| `stripeCustomerId` | string | yes (in practice) | `null` until the user has started a checkout |
| `subscriptionStartDateUTC` | string (date-time) | no | `0001-01-01T00:00:00` for a user who never subscribed (DB `-infinity` sentinel; `MyHub.VideoHosting.DTOs/SubscriptionPolicy.cs:5-20`) |
| `subscriptionEndDateUTC` | string (date-time) | no | Same sentinel rule |
| `hangfireJobId` | string | yes | Id of the deferred-subscription background job (cooling-off). It is an internal value, exposed here. |
| `address` | `InvoiceAddressDto` | yes | See Address.md for the fields (`id, userId, firstName, lastName, street, houseNo, appartmentNo, postCode, city, country`) |
| `createdAtUtc` | string (date-time, UTC `Z`) | yes | When the account was created. `null` = unknown (accounts from before 2026-12-24). Filled in `GET /users` and the exports only. |
| `emailConfirmedAtUtc` | string (date-time, UTC `Z`) | yes | First confirmation of the e-mail; never changed by a later confirmation or an address change. `null` = unconfirmed or unknown. |
| `lastSignInAtUtc` | string (date-time, UTC `Z`) | yes | Last successful interactive sign-in (password, authenticator code or recovery code). A refresh-token exchange does not count. `null` = none recorded. |

---

### `GET /users`
- **Source:** `MyHub.VideoHosting.API/Controllers/UsersController.cs:44`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearer, Roles = "admin,ADMIN")]` (:43)
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| `pageNumber` | int | no (default `1`) | Must be > 0 (:46-49) |
| `pageSize` | int | no (default `10`) | 1 to 100 (`UsersController.MaxUsersPageSize`); anything else is a 400. |
| `search` | string | no (default `""`) | Substring match on `Email` or `UserName`, any letter case, surrounding blanks ignored. Runs in the SQL query, before paging. |
| `role` | string | no (default `any`) | `any` (or empty), or a role name (`admin` / `subscriber` / `nonsubscriber` / `creator`), any letter case. Runs in the SQL query, before paging. A user without a role is listed under `any` only. |
| `sort` | string | no (default: by email) | `email`, `registered_asc` (oldest first) or `registered_desc` (newest first); case-insensitive. Accounts with an unknown registration date come last in both registration orders; ties go by email. Anything else is a 400. |

- **Response 200:** `UsersPaginatedResultDto` (`MyHub.VideoHosting.DTOs/OAuth/UsersPaginatedResultDto.cs:9-23`)

| field | type | nullable | notes |
|---|---|---|---|
| `users` | `MyHubUserDto[]` | no | See the shared DTO above. Ordered by `sort` (default: email). |
| `hasMore` | boolean | no | `currentPage < totalPages` |
| `currentPage` | number | no | Echo of `pageNumber` |
| `totalPages` | number | no | `ceil(count(users matching search and role) / pageSize)`; `0` when nothing matches. |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | ok | `UsersPaginatedResultDto` |
| 400 | `pageNumber <= 0` or `pageSize <= 0` | plain string `PageNumber and PageSize must be greater than zero.` |
| 400 | `pageSize > 100` | plain string `PageSize must be at most 100.` |
| 400 | unknown `sort` | plain string `Sort must be one of: email, registered_asc, registered_desc.` |
| 401 / 403 | auth | empty |
| 500 | any unhandled error | Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`) |

- **Caching:** None set in code.
- **Example:**
```http
GET /users?pageNumber=1&pageSize=2&search=example&role=any HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
{
  "users": [
    {
      "id": "8e1f0c2a-6b7d-4e3f-a1b2-c3d4e5f60718",
      "userEmail": "jane@example.com",
      "role": "subscriber",
      "isActive": true,
      "stripeCustomerId": "cus_123",
      "subscriptionStartDateUTC": "2026-10-01T00:00:00",
      "subscriptionEndDateUTC": "2026-11-01T00:00:00",
      "hangfireJobId": null,
      "address": null
    }
  ],
  "hasMore": true,
  "currentPage": 1,
  "totalPages": 3
}
```
- **Queries:** one count and one page query; each user's roles (`role`, names comma-separated in name order, `""` for none) and address come with the page.

---

### `GET /users/IsASubscriber`
- **Source:** `MyHub.VideoHosting.API/Controllers/UsersController.cs:61`
- **Auth:** authenticated (JwtBearer, :60)
- **Params / body:** none
- **Behaviour:** reads the caller's row from the DB and returns `SubscriptionPolicy.HasActiveSubscription(start, end, UtcNow)` (UsersRepository.cs:157-163; SubscriptionPolicy.cs:26-27). This is live DB state, not the token's role claim. It returns `false` when the user row does not exist.
- **Response 200:** JSON boolean, `true` or `false`.
- **Status codes:** 200; 401 (JwtBearer, empty); 500 on an unhandled error.
- **Caching:** None set in code.
- **Example:**
```http
GET /users/IsASubscriber HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
true
```

---

### `GET /users/SubscriptionDates`
- **Source:** `MyHub.VideoHosting.API/Controllers/UsersController.cs:75`
- **Auth:** authenticated (JwtBearer, :74)
- **Params / body:** none
- **Response 200:** `SubscriptionDateRange` (`MyHub.VideoHosting.DTOs/Films/SubscriptionDateRange.cs:9-21`)

| field | type | nullable | notes |
|---|---|---|---|
| `dateRanges` | string | no | `$"{start} - {end}"` using `DateTime.ToString()` (:19). The format follows the **current request culture**: request localization is enabled at Program.cs:531-535. Display only; do not parse it. |
| `startDateUTC` | string (date-time) | no | |
| `endDateUTC` | string (date-time) | no | May be in the past for a lapsed subscription |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | the user has non-sentinel dates | `SubscriptionDateRange` |
| 204 | the user never subscribed (end date is the sentinel, UsersRepository.cs:184), or no user row (:181) | empty (`null` value → no-content formatter) |
| 401 | JwtBearer | empty |
| 500 | unhandled | Production: ProblemDetails (status, generic title, traceId; KAN-149) |

- **Caching:** None set in code.
- **Example:**
```json
{ "dateRanges": "10/1/2026 12:00:00 AM - 11/1/2026 12:00:00 AM", "startDateUTC": "2026-10-01T00:00:00", "endDateUTC": "2026-11-01T00:00:00" }
```

---

### `POST /users/OrderCancellation`
- **Source:** `MyHub.VideoHosting.API/Controllers/UsersController.cs:109`
- **Auth:** authenticated (JwtBearer, :103). No role is required.
- **Body:** optional. `[FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] OrderCancellationRequestDto?` (:113). The DTO is defined at `MyHub.VideoHosting.API/DTOs/OrderCancellationDtos.cs:16-20`.

| name | type | required | notes |
|---|---|---|---|
| `entitlementId` | GUID | no | Present and non-empty → **one-time purchase withdrawal** of that entitlement (from `GET /entitlements/mine`). Absent, `null` or `00000000-…` → **pending subscription order cancellation** (:122). |

- **Behaviour — one-time path** (:122-142): `WithdrawalService.WithdrawFromPurchase(userId, entitlementId)` (wired at Program.cs:293-294). Ownership is checked inside the query. On success the entitlement is marked withdrawn and the payment refunded.
- **Behaviour — subscription path** (:146-185):
  1. Load the user; if there is none → 404 `user_not_found`.
  2. No `HangfireJobId` → 409 `no_pending_order`.
  3. Delete the deferred-subscription Hangfire job; a failure is only logged (:165-167).
  4. Refund the latest payment (`CheckoutService.RefundCanceledOrder`, `MyHub.VideoHosting.Infrastructure/Stripe/CheckoutService.cs:70-81`). On failure → 502 `refund_failed`.
  5. Reset the subscription dates to now − 1 h (`MyHub.VideoHosting.Services/UsersService.cs:80-86`) → 200 `order_cancelled`.
- **Response (every status):** `OrderCancellationResponseDto` record (OrderCancellationDtos.cs:31-36)

| field | type | nullable | notes |
|---|---|---|---|
| `success` | boolean | no | `true` only on 200 |
| `code` | string | no | Machine-readable code (table below) |
| `message` | string | no | Human-readable text (English) |
| `entitlementId` | GUID | yes | Echoed on the one-time path; `null` on the subscription path |
| `withdrawnAtUtc` | string (date-time) | yes | Set only on a successful withdrawal |

- **Status codes and `code` values:**

| HTTP | `code` | path | condition / source |
|---|---|---|---|
| 200 | `withdrawn` | one-time | `WithdrawalOutcome.Withdrawn` (= 0) (:130; codes at `MyHub.VideoHosting.Contracts/Payments/WithdrawalResult.cs:56-77`) |
| 404 | `entitlement_not_found` | one-time | Not found or not owned by the caller (`EntitlementNotFound` = 1) (:131) |
| 409 | `entitlement_already_withdrawn` | one-time | `AlreadyWithdrawn` = 2 (:134) |
| 409 | `withdrawal_not_offered` | one-time | `WithdrawalNotOffered` = 3. Retired: it is no longer produced (WithdrawalResult.cs:22-34) but still mapped (:136). |
| 409 | `cooling_off_window_closed` | one-time | `WindowElapsed` = 4: access has already started, or `AccessFromUtc` is null (:135) |
| 502 | `refund_failed` | one-time | `RefundFailed` = 5. The entitlement stays active (:139). |
| 409 | `withdrawal_refused` | one-time | Fallback for an unknown outcome (:140; WithdrawalResult.cs:76) |
| 200 | `order_cancelled` | subscription | :184-185 |
| 404 | `user_not_found` | subscription | :147-149 |
| 409 | `no_pending_order` | subscription | `HangfireJobId` empty (:154-159) |
| 502 | `refund_failed` | subscription | Stripe refund failed; dates left untouched (:170-178) |
| 401 | `unauthenticated` | both | No `nameid` claim (:116-118); unreachable for API-minted tokens |
| 401 | — | both | JwtBearer failure: empty body (not the DTO) |
| 400 | — | both | Malformed JSON body (e.g. `entitlementId` not a GUID) → ValidationProblemDetails |
| 500 | — | both | Unhandled: Production ProblemDetails (status, generic title, traceId; KAN-149) |

The `WithdrawalOutcome` enum itself is never serialized; only the string `code` goes on the wire.

- **Caching:** None set in code.
- **Example (one-time withdrawal):**
```http
POST /users/OrderCancellation HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
Content-Type: application/json

{ "entitlementId": "a3c1e2f4-5b6d-4e7f-8a9b-0c1d2e3f4a5b" }
```
```json
{ "success": true, "code": "withdrawn", "message": "Purchase withdrawn and refunded.", "entitlementId": "a3c1e2f4-5b6d-4e7f-8a9b-0c1d2e3f4a5b", "withdrawnAtUtc": "2026-10-23T09:12:44Z" }
```
- **Example (subscription order, no body):**
```http
POST /users/OrderCancellation HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
Content-Length: 0
```
```json
{ "success": false, "code": "no_pending_order", "message": "There is no pending subscription order to cancel. To withdraw from a one-time purchase, send its entitlementId.", "entitlementId": null, "withdrawnAtUtc": null }
```
- **Quirk:** a body of `{}` or `{"entitlementId":"00000000-0000-0000-0000-000000000000"}` falls through to the **subscription** path (:122), which deletes the pending subscription job and refunds. Make sure the client never sends an empty GUID when it means a one-time withdrawal.

---

### `POST /users/SubscriptionCancellation`
- **Source:** `MyHub.VideoHosting.API/Controllers/UsersController.cs:193`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearer, Roles = "subscriber,Subscriber,SUBSCRIBER")]` (:192). The token role is `subscriber` only if the subscription was active **when the token was minted** (AuthController.cs:393-398). Admins get role `admin`, so they always receive 403 here.
- **Params / body:** none
- **Behaviour** (:195-223):
  1. Load the user; if there is none → 400.
  2. `datesActive = start < now && end < now` (:204).
  3. `userHasSubscription = CheckoutService.HasUserActiveSubscription(stripeCustomerId)`, which queries Stripe live (CheckoutService.cs:31-32).
  4. If both are true → `CancelSubscription(userId)` (CheckoutService.cs:86-95), then 200. Otherwise → 402.
- **Response:**

| code | condition | body |
|---|---|---|
| 200 | cancellation call made | empty. The `bool` returned by `CancelSubscription` is ignored (:208), so 200 is returned even if Stripe reported failure. |
| 402 | the date check or the Stripe check is false | JSON `{"message":"Subscription already canceled"}` (:212) |
| 400 | user not found (:203), any exception (:215-219), or no `nameid` (:223) | ProblemDetails (`BadRequest()` under `[ApiController]`) |
| 401 / 403 | auth | empty |

- **Caching:** None set in code.
- **Example:**
```http
POST /users/SubscriptionCancellation HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
{ "message": "Subscription already canceled" }
```
- **Bug (as written):** the date check at :204 requires **`end < now`**, i.e. a subscription that has already **ended**. For a currently active subscription (`end > now`) the endpoint returns **402 "Subscription already canceled"** and does not cancel anything. Combined with the role gate, cancellation can only proceed in the window where the token still says `subscriber` (minted while active, valid ≤ 1 h) but the end date has just passed, and Stripe still reports the subscription as active.

---

### `GET /users/GetAllUsersExcel`
- **Source:** `MyHub.VideoHosting.API/Controllers/UsersController.cs:228`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearer, Roles = "admin,ADMIN")]` (:227)
- **Params / body:** none
- **Response 200:** a file download. `Content-Type: application/vnd.openxmlformats-officedocument.spreadsheetml.sheet`, filename `users.xlsx` (:245). There is one sheet, "Users", with the columns Email, Role (comma-joined), Is Active (`Yes`/`No` = EmailConfirmed), Invoice Period Start Date UTC, Invoice Period End Date UTC (both empty for a user who never subscribed, the `DateTime.MinValue` sentinel), Stripe Customer ID, then Registered (UTC), E-mail confirmed (UTC) and Last sign-in (UTC) as date-time cells (`yyyy-mm-dd hh:mm:ss`), empty when unknown, then the invoice address: First name, Last name, Street, House no., Apartment no., Post code, City, Country, all empty for a user without an address (`MyHub.VideoHosting.Services/UsersService.cs`). Users are in e-mail order.
- **Status codes:** 200 file; 400 plain string `Failed to generate Excel file. Inspect logs.` when generation throws or returns null (:237-248); 401/403 auth (empty); 500 on an unhandled error.
- **Caching:** None set in code.
- **Example:**
```http
GET /users/GetAllUsersExcel HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
(binary `.xlsx` body)

---

### `GET /users/GetAllUsersJson`
- **Source:** `MyHub.VideoHosting.API/Controllers/UsersController.cs:253`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearer, Roles = "admin,ADMIN")]` (:252)
- **Params / body:** none
- **Response 200:** a file download, `Content-Type: application/json`, filename `users.json` (:260). The body is serialized with `JsonSerializer.Serialize(usersDTOs)` using **default** `System.Text.Json` options (:259), **not** the MVC web defaults, so **property names are PascalCase**. The elements are `MyHubUserDownloadDTO` (`MyHub.VideoHosting.API/DTOs/MyHubUserDownloadDTO.cs:3-21`):

| field | type | nullable | notes |
|---|---|---|---|
| `UserEmail` | string | no | |
| `Role` | string | no | Comma-joined role names |
| `IsUserActive` | string | no | `"Yes"` / `"No"` (EmailConfirmed) |
| `InvoicePeriodStartDateUTC` | string | yes | ISO 8601 UTC, independent of the server culture; `null` for a user who never subscribed (the `DateTime.MinValue` sentinel is not exported) |
| `InvoicePeriodEndDateUTC` | string | yes | Same |
| `StripeCustomerId` | string | yes | |
| `CreatedAtUtc` | string | yes | ISO 8601 UTC, e.g. `2026-12-24T16:05:09.1234567Z`; `null` = unknown |
| `EmailConfirmedAtUtc` | string | yes | Same format; `null` = unconfirmed or unknown |
| `LastSignInAtUtc` | string | yes | Same format; `null` = none recorded |
| `FirstName`, `LastName`, `Street`, `HouseNo`, `AppartmentNo`, `PostCode`, `City`, `Country` | string | no | Invoice address; each is `""` for a user without an address |

Default `System.Text.Json` options also escape non-ASCII characters (for example `ą`).

- **Status codes:** 200; 401/403 auth (empty); 500 on an unhandled error.
- **Caching:** None set in code.
- **Example:**
```json
[ { "UserEmail": "jane@example.com", "Role": "subscriber", "IsUserActive": "Yes", "InvoicePeriodStartDateUTC": "2026-10-01T00:00:00.0000000Z", "InvoicePeriodEndDateUTC": "2026-11-01T00:00:00.0000000Z", "StripeCustomerId": "cus_123", "CreatedAtUtc": "2026-09-30T18:12:00.0000000Z", "EmailConfirmedAtUtc": null, "LastSignInAtUtc": null, "FirstName": "", "LastName": "", "Street": "", "HouseNo": "", "AppartmentNo": "", "PostCode": "", "City": "", "Country": "" } ]
```
