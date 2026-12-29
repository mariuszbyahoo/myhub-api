# Auth endpoints (OAuth2 authorization-code + PKCE IdP)

- **Controller:** `AuthController` — `MyHub.VideoHosting.API/Controllers/AuthController.cs:24`
- **Route prefix:** `/auth` (`[Route("[controller]")]`, AuthController.cs:22; ASP.NET Core routing is case-insensitive, so `/Auth/...` also matches)
- **Class-level attributes:** `[ApiController]` (AuthController.cs:23). No class-level `[Authorize]` / `[AllowAnonymous]`; no action carries one either — every action here is anonymous at the authorization layer and does its own cookie/token checks.
- **[RestrictOrigin]:** not used on this controller.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/auth/isAuthenticated` | anonymous (reads the `stac` cookie itself) | Side-effect-free session probe: validate the `stac` cookie, re-sync the Identity cookie on success, report who is signed in. Never refreshes or deletes `ltrt` (KAN-151) |
| GET | `/auth/authorize` | anonymous (uses Identity cookie if present) | OAuth2 authorization endpoint (code + PKCE); redirects to login or back to the client with `code` |
| POST | `/auth/token` | anonymous | OAuth2 token endpoint: `authorization_code` and `refresh_token` grants; sets `stac` + `ltrt` cookies |
| POST | `/auth/logout` | anonymous | Sign out of the Identity cookie, revoke the refresh token, delete auth cookies |

**Rate limiting (KAN-182):** `GET /auth/authorize` (policy `AuthAuthorize`, per client IP) and `POST /auth/token` (policy `AuthToken`, per client IP + `client_id`) are rate-limited; over the limit the response is `429` with a `Retry-After` header and an `application/problem+json` body. `POST /account/login` is limited too (`AccountLogin`). Defaults and config keys: `deploy/RUNBOOK.md`, "Rate limiting".

There is no userinfo / introspection / revocation / JWKS / discovery (`.well-known`) endpoint in this controller. The only "who am I" endpoint is `GET /auth/isAuthenticated`.

---

## Concepts a new client must know

### Cookies issued and consumed

| Cookie | Set where | Value | Lifetime | HttpOnly | Secure | SameSite | Domain | Path |
|---|---|---|---|---|---|---|---|---|
| `stac` (access token) | AuthController.cs:325 (code grant), :369 (refresh grant) | HS256 JWT (see "Access token") | `Expires = UtcNow + 1h` (`ReturnAuthCookieOptions(1)`, :324/:368 → :578-586) | true (:582) | true (:583) | `Lax` (`Auth/TokenCookies.cs`) | not set → host-only cookie on the API host | not set → framework default `/` |
| `ltrt` (refresh token) | AuthController.cs:328 (code grant), :372 (refresh grant) | 43-char base64url string (32 CSPRNG bytes, no padding; JwtGenerator.cs:39-48) | `Expires = UtcNow + 8h` (`ReturnAuthCookieOptions(8)`, :327/:371) | true | true | `Lax` | host-only | `/` |
| `.AspNetCore.Identity.Application` (Identity application cookie) | `SignInManager.SignInAsync(user, false)` in `/auth/isAuthenticated` (AuthController.cs:147 → `MyHub.VideoHosting.Services/IdP/MyHubSignInManager.cs:64-68`); also by `POST /account/login*` | ASP.NET Core Identity ticket | `isPersistent: false` → browser-session cookie. Ticket lifetime / sliding expiration / SameSite are not overridden in code (`ConfigureApplicationCookie` at `MyHub.VideoHosting.API/Program.cs:482-496` only sets the redirect events) → **[UNVERIFIED]** framework defaults apply (14-day sliding ticket, `SameSite=Lax`, HttpOnly). | — | — | — | — | — |

Notes:
- The `stac` cookie is how the JwtBearer scheme receives the token: `OnMessageReceived` copies `Request.Cookies["stac"]` into `context.Token` (Program.cs:462-470). A standard `Authorization: Bearer <jwt>` header is also accepted by the JwtBearer handler when no `stac` cookie is present (the event only overrides the token when the cookie exists). **[UNVERIFIED at runtime]**, since this is framework behaviour.
- Because `stac`/`ltrt` have no `Domain`, they are host-only on the API host. They are `SameSite=Lax`, so only a client on the same site as the API can use them, with `fetch(..., {credentials: "include"})` and an origin CORS allows with credentials. The production CORS allow-list is the `ClientUrl` config value, split on `,`/`;` (Program.cs:141-150). The Development allow-list is hard-coded to `https://localhost:44495` (Program.cs:152-156).

### Cookie deletions

| Where | Cookies | Options used |
|---|---|---|
| `/auth/isAuthenticated`, token-validation failure — bad signature/issuer/audience, NOT expiry (AuthController.cs:122-123) | `stac`, `ltrt` | **No options** → `Path=/`, no `Secure`, no `SameSite`. |

Since KAN-151, `/auth/isAuthenticated` deletes nothing for a missing, unreadable or expired `stac` (previously it deleted `stac` + `ltrt` there).
| `/auth/logout` (AuthController.cs:246-252) | `ltrt` (only if present in request) | HttpOnly, Secure, SameSite=Lax |
| `/auth/logout` (AuthController.cs:256-262) | `stac` (only if present) | HttpOnly, Secure, SameSite=Lax |
| `/auth/logout` (AuthController.cs:273) | `.AspNetCore.Identity.Application` (only if present) | No options. The `cookieOptions` built at :267-272 are never passed. |
| `/auth/logout` (AuthController.cs:238) | Identity cookie via `SignInManager.SignOutAsync()` | framework |

### Access token (`stac`) — minted by `JwtGenerator.GenerateAccessToken`

`MyHub.VideoHosting.Services/OAuth/JwtGenerator.cs:15-37` (called through `AccessTokenService.GetNewAccessToken`, `MyHub.VideoHosting.Services/OAuth/AccessTokenService.cs:23-27`):

| Claim / field | Value | Source |
|---|---|---|
| `nameid` (`ClaimTypes.NameIdentifier`) | user id, **UPPER-cased** GUID | JwtGenerator.cs:25 |
| `client_id` | client id, UPPER-cased | JwtGenerator.cs:26 |
| `email` (`ClaimTypes.Email`) | user email, UPPER-cased | JwtGenerator.cs:27 |
| `role` (`ClaimTypes.Role`) | exactly one of `admin` / `subscriber` / `nonsubscriber` (see "Role in the token") | JwtGenerator.cs:28 |
| `exp` | now + 1 hour | JwtGenerator.cs:30 |
| `iss` | `{Request.Scheme}://{Request.Host}{Request.PathBase}` of the **token request** | AuthController.cs:309, :363 → JwtGenerator.cs:31 |
| `aud` | client id, UPPER-cased | JwtGenerator.cs:32 |
| alg | HS256, key = config `JWTSecretKey` (UTF-8 bytes, at least 32 bytes, otherwise startup fails) | JwtGenerator.cs:18, :33; `MyHub.VideoHosting.Services/OAuth/JwtSigningKey.cs:24-69` |

Validation by the JwtBearer scheme (Program.cs:447-460): issuer must equal config `ApiUrl`. Audience must equal **config `ClientId`** (case-insensitive, Program.cs:176, :457-458). Lifetime and signature are checked.

> **Important for a second client app:** the JwtBearer scheme accepts exactly one audience, the configured `ClientId`. A token minted for any other registered `client_id` passes `/auth/token` and `/auth/isAuthenticated` (which validates against the `clientId` query parameter, AuthController.cs:88-89). It then gets **401 from every JwtBearer-protected endpoint**. A new client app must reuse the configured `ClientId`, or the API config/code must change.
>
> The `iss` claim is built from the incoming request's scheme and host (AuthController.cs:309/363), but JwtBearer validates it against config `ApiUrl`. If the token request reaches the API under a different host or scheme (for example, without the forwarded headers honoured at Program.cs:168-173), the minted token fails validation everywhere.

The token response advertises `expires_in = 3600` (AuthController.cs:334, :378). This value is hard-coded and matches JwtGenerator.cs:30.

### Refresh token (`ltrt`)

- Generated by `JwtGenerator.GenerateRefreshToken` (JwtGenerator.cs:39-48): `RandomNumberGenerator.GetBytes(32)` (256 bits) encoded as base64url without padding — 43 chars from `[A-Za-z0-9_-]`, no modulo mapping. `Expires = UtcNow + 8h` (:45). Tokens issued before KAN-180 (32 alphanumeric chars) stay valid until they expire.
- Stored in table `RefreshTokens` (`RefreshTokenDAO`: Id, Token, CreatedAt, Expires, IsRevoked, UserId, FamilyId; `MyHub.VideoHosting.DAL/DAOs/OAuth/RefreshTokenDAO.cs`; DbSet `AppDbContext.cs:26`; index on `FamilyId`). The token is stored **in plaintext**. It is **not bound to a client_id**.
- Valid when the row exists, `!IsRevoked`, and `Expires > UtcNow` (`RefreshTokenRepository.IsTokenValid`).
- **Rotation (KAN-152, RFC 9700 §4.14.2):** per token, inside a **family** (`RefreshTokenService.GetNewRefreshToken` / `RotateRefreshToken`, `MyHub.VideoHosting.Services/OAuth/RefreshTokenService.cs`).
  - A login (`authorization_code` grant) starts a **new family** and does not touch the user's other families. Several devices/browsers can be signed in at once. The login also deletes that user's rows whose `Expires` has passed.
  - A refresh marks **only the presented row** `IsRevoked = true` and saves a successor in the same family. The revoke is a concurrency-checked `UPDATE ... WHERE "IsRevoked" = false` (`IsRevoked` is an EF concurrency token); the successor is saved only after the revoke won.
  - **Reuse detection:** presenting a row that is already revoked (rotated or logged out) revokes **every row of its family** and returns `400 {"error":"invalid_grant"}`. Other families of the user keep working. Integration tests: `Token_refresh_two_devices_refresh_independently`, `Token_refresh_replay_of_a_rotated_token_revokes_that_family_only` (`MyHub.VideoHosting.IntegrationTests/OAuthFlowTests.cs`).
  - **No sliding:** the successor inherits the family's original `Expires` (8 h after login), and the `ltrt` cookie's `Expires` is set to that instant. After 8 h the user logs in again.
  - **Concurrent refreshes of one token:** exactly one wins. The loser is treated as reuse, so the family is revoked and that session ends. **No grace window** is implemented; clients must single-flight their refresh.
  - Rows that existed when migration `AddRefreshTokenFamily` ran got `FamilyId = Id` (one family each), so pre-existing sessions survived the deploy.
- Logout revokes the presented token's **whole family** (`RefreshTokenRepository.RevokeRefreshTokenFamily`) instead of deleting it. Other devices stay signed in.

### Authorization codes

- Generated by `AuthCodeGenerator.GenerateAuthorizationCode()` (`MyHub.VideoHosting.Services/OAuth/AuthorizationCodeService.cs:19`). Before saving, all previous codes for the same (user, client) are deleted (:20 → `MyHub.VideoHosting.DAL/Repositories/OAuth/AuthorizationCodeRepository.cs:73-83`).
- Stored in table `AuthorizationCodes` with Code, ClientId, UserId, RedirectUri, CodeChallenge (URL-decoded), CodeChallengeMethod, and `Expiration = UtcNow + 1 minute` (AuthorizationCodeRepository.cs:32-48).
- **Codes are single-use** (RFC 6749 §4.1.2, KAN-148). `/auth/token` deletes the code (`AuthorizationCodeRepository.RedeemAuthorizationCodeAsync`, AuthorizationCodeRepository.cs:72-93) after the PKCE check and before minting tokens. The DELETE must affect exactly one row. A concurrent exchange that loses the race gets `DbUpdateConcurrencyException` → `400 {"error":"invalid_grant"}`. A replay finds no row → `invalid_grant`.
- Tokens already issued for a code are not revoked on replay (the RFC's SHOULD). Refresh tokens have no column linking them to the code, so this would need a schema change.
- `TokenCleanupWorker` (`MyHub.VideoHosting.Domain/BackgroundWorkers/TokenCleanupWorker.cs:19-30`, registered at Program.cs:416) deletes **expired authorization codes** every 30 seconds (AuthorizationCodeRepository.cs:26-31). It does **not** clean refresh tokens. Revoked refresh-token rows stay until they expire (needed for reuse detection); expired rows are deleted at that user's next login (KAN-152).

### Role in the token

At token issuance (both grants), roles are loaded as a comma-joined list of the user's Identity role **NormalizedName**s (AuthorizationCodeRepository.cs:63-66; RefreshTokenRepository.cs:80-83). Then:
- If any of them is admin (case-insensitive, `RoleClaims.ContainsAdmin`, `MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:32-33`), the token role is `admin` (AuthController.cs:311-312, :357-358).
- Otherwise `CheckSubscriptionStatus` (AuthController.cs:391-406) **mutates the user's Identity roles**. If `SubscriptionPolicy.HasActiveSubscription(start, end, now)` (`MyHub.VideoHosting.DTOs/SubscriptionPolicy.cs:26-27`: both dates at least 2000-01-01, `start < now < end`), the user gets `subscriber` and loses `nonsubscriber`. Otherwise it is the reverse. The token role becomes that value.
- So the subscription state in the token is a snapshot from mint time, and it can be up to 1 h stale.

### OAuth client validation (redirect_uri / client_id)

Implemented by `ClientStore` (`MyHub.VideoHosting.DAL/Repositories/OAuth/ClientStore.cs`) behind the pass-through `OAuthClientService` (`MyHub.VideoHosting.Services/OAuth/OAuthClientService.cs:8-40`):

1. **redirect_uri exists anywhere** (`ValidateRedirectUriInternal`, AuthController.cs:541-549 → `ClientStore.IsRedirectUriPresentInDatabase`, ClientStore.cs:35-40): there must be some `OAuthClients` row whose `RedirectUri` **exactly equals** the supplied string (case-sensitive, no normalization, no trailing-slash tolerance). If not: `400 {"error":"Invalid redirect_uri"}`.
2. **client_id** (`ValidateClientIdInternal`, AuthController.cs:526-540): it must parse as a GUID (else `invalid_request`). If it is not `Guid.Empty`, a row with that `Id` must exist (`ClientStore.FindByClientIdAsync`, ClientStore.cs:19-34), else `unauthorised_client`. **`00000000-0000-0000-0000-000000000000` skips the lookup and passes** (:534).
3. **redirect_uri registered to that client** (AuthController.cs:519-524 → `ClientStore.WasRedirectUriRegisteredToClient`, ClientStore.cs:70-81): the client is found by GUID (case-insensitive), and its single `RedirectUri` must exactly equal the supplied value. Else `400 {"error":"Invalid redirect_uri"}`.

Each client has **exactly one** redirect URI (a single `RedirectUri` column). `ClientSecret` and `AllowedScopes` are loaded but **never checked**: there is no client authentication and no `scope` parameter. All clients are public PKCE clients.

### PKCE

- `/authorize` only requires `code_challenge` and `code_challenge_method` to be **non-blank** (AuthController.cs:435-436). It does not validate the method value. `plain`, or any other string, is accepted and stored.
- `/token` (`ClientStore.IsCodeWithVerifierValid`, ClientStore.cs:42-68), checked in this order:
  1. `code_verifier` blank → `invalid_request` (:45)
  2. code not found (never issued, purged, or already redeemed) → `invalid_grant` (:46)
  3. code's ClientId ≠ `client_id` (case-insensitive) → `invalid_request` (:47)
  4. code expired → `invalid_grant` (:48)
  5. Method compared case-insensitively to `s256` (:50). If S256: `BASE64URL(SHA256(UTF8(code_verifier)))` without padding must equal the stored challenge exactly, else `invalid_grant` (:52-60). **Any other method (including `plain`) → `invalid_request`** (:61-65). In practice S256 is the only working method.
- The stored challenge is `WebUtility.UrlDecode(code_challenge)` (AuthorizationCodeRepository.cs:40). Base64url challenges contain no `%` or `+`, so this is harmless for spec-compliant clients.
- Neither PKCE nor `/token` compares the `redirect_uri` sent to `/token` with the one stored on the code. `/token` only checks that it is the client's registered URI (AuthController.cs:297).

---

## Endpoints

### `GET /auth/isAuthenticated`
- **Source:** `MyHub.VideoHosting.API/Controllers/AuthController.cs:75`
- **Auth:** anonymous (no `[Authorize]`). Reads only the `stac` cookie (:78). It does **not** read, rotate or delete `ltrt` (KAN-151).
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| `clientId` | string | yes (see note) | Note the camelCase name (not `client_id`). Used as the expected JWT audience (case-insensitive, :95-96). Declared as non-nullable `string` in a `<Nullable>enable</Nullable>` project under `[ApiController]`. **[UNVERIFIED]** If omitted, it is likely rejected by model validation with `400` ValidationProblemDetails before the action runs. |

- **Body:** none.
- **Behaviour:**
  1. If `stac` is a readable JWT (:100), validate issuer = config `ApiUrl`, audience = `clientId`, lifetime, and signature (:84-98, :104).
     - Valid → email and canonical role taken from the claims (:105-106; `RoleClaims.CanonicalRole`, RoleNames.cs:43-48).
     - **Expired** (`SecurityTokenExpiredException`, :108) → return 200 `{"isAuthenticated": false}` (:113). **No inline refresh, no cookie set or deleted.** The client refreshes with `POST /auth/token` `grant_type=refresh_token`.
     - Any other `SecurityTokenException` (bad signature/audience/issuer — a tampered or foreign token) → delete `stac` + `ltrt` (no options) and return **401** `{"isAuthenticated": false}` (:115-125).
  2. If email and role were found: look up the user by email. If the user exists, **sign in the Identity application cookie** (`SignInAsync(user, false)`, :135-139). This happens on every call, to keep the cookie in step with the `stac` user. Then return 200 with the user (:140). This is the only `Set-Cookie` the probe can emit on success; it is kept because the cookie-scheme paths depend on it (see quirks).
  3. Otherwise (no `stac` cookie, unreadable `stac`, or a valid `stac` without email/role): return 200 `{"isAuthenticated": false}` (:141-149). **No cookie is deleted**: `ltrt` stays valid, so the 8 h refresh window survives the 1 h `stac` expiry.
- **Response 200 (authenticated):** anonymous object (:140)

| field | type | nullable | notes |
|---|---|---|---|
| `isAuthenticated` | boolean | no | `true` |
| `email` | string | no | The email claim. **Upper-cased** (JwtGenerator.cs:27). |
| `userRole` | string | no | `admin` \| `subscriber` \| `nonsubscriber` (see "Role in the token") |

- **Response 200 / 401 (not authenticated):** `{"isAuthenticated": false}` (:113, :124, :148).
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | valid `stac` | `{isAuthenticated:true,email,userRole}` |
| 200 | no `stac`, unreadable `stac`, or expired `stac` (`ltrt` untouched — call the refresh grant next) | `{isAuthenticated:false}` |
| 401 | `stac` readable but fails validation (signature/issuer/audience) | `{isAuthenticated:false}` (JSON) |
| 400 | **[UNVERIFIED]** `clientId` missing → implicit-required model validation | ValidationProblemDetails |
| 500 | unhandled exception | Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`); Development: developer exception page |

- **Caching:** None set in code.
- **Client pattern (KAN-151):** on `{isAuthenticated:false}` with status 200, call `POST /auth/token` `grant_type=refresh_token` once (single-flight). `200` → you have a fresh `stac` + `ltrt`; call `isAuthenticated` again for email/role. `400` (`"invalid refresh_token"` or `{"error":"invalid_grant"}`) → the session is over; start the authorization-code flow.
- **Example:**
```http
GET /auth/isAuthenticated?clientId=3f2a9c1e-1111-4a7b-9c55-0a1b2c3d4e5f HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOiJIUzI1NiIs...; ltrt=Q8m2...
```
```json
{ "isAuthenticated": true, "email": "JANE@EXAMPLE.COM", "userRole": "subscriber" }
```
- **Notes / quirks:**
  - Since KAN-151 the endpoint has no side effects on tokens: it never rotates, refreshes or revokes the refresh token, and no longer mutates Identity roles (that only happened through `CheckSubscriptionStatus` during the removed inline refresh). Refresh is explicit, via `POST /auth/token` (RFC 6749 §6).
  - The one remaining side effect is the Identity application cookie re-sync on a valid `stac`. It is kept on purpose: `/auth/authorize` (SSO — it checks `User.Identity.IsAuthenticated` under the cookie scheme) and the `/account/manage/*` API authenticate by the Identity cookie, not by `stac`. Without the re-sync a stale cookie for a previous user would survive a `stac` switch to another user (the F2 account-divergence bug), or a valid-`stac` user would be bounced to the login page by `/auth/authorize`.
  - Audience is checked against the caller-supplied `clientId`, not config `ClientId`. So this endpoint can report `true` for a token that JwtBearer endpoints reject (see "Important for a second client app").

---

### `GET /auth/authorize`
- **Source:** `MyHub.VideoHosting.API/Controllers/AuthController.cs:161`
- **Auth:** anonymous. `User.Identity.IsAuthenticated` (:174) is evaluated against the **default authenticate scheme = Identity application cookie** (Program.cs:441). It is not evaluated against `stac`.
- **Query params:** (all bound as nullable strings, :161-163)

| name | type | required | notes |
|---|---|---|---|
| `client_id` | GUID string | yes | Registered `OAuthClients.Id` (case-insensitive). See "OAuth client validation". |
| `redirect_uri` | string | yes | Must exactly equal that client's `RedirectUri` |
| `response_type` | string | yes | Must be exactly `code` (case-sensitive, :437) |
| `state` | string | yes | Must be non-blank (:434). Echoed back. |
| `code_challenge` | string | yes | Non-blank (:435). Base64url SHA-256 of the verifier. |
| `code_challenge_method` | string | yes | Non-blank (:436). Only `S256` works at `/token` (any case). |

- **Body:** none.
- **Flow:**
  1. Sets `Cache-Control: no-store` (:167).
  2. Validates parameters (:168 → `ValidateAuthRequestParameters`, :426-441) in this order:
     - redirect_uri exists in DB → else 400 JSON `{"error":"Invalid redirect_uri"}` (:471-479)
     - client_id parses → else 400 `{"error":"invalid_request"}`. Exists → else 400 `{"error":"unauthorised_client"}` (:498-517). These are returned as 400 JSON, **not redirected**, despite `redirectsErrorsToClientApp=true`.
     - redirect_uri registered to that client → else 400 `{"error":"Invalid redirect_uri"}` (:519-524)
     - `response_type` blank → **302** to `redirect_uri?error=unsupported_response_type[&state=…]` (:433)
     - `state` blank → 302 `redirect_uri?error=invalid_request` (:434)
     - `code_challenge` blank → 302 `…error=invalid_request&state=…` (:435)
     - `code_challenge_method` blank → 302 `…error=invalid_request&state=…` (:436)
     - `response_type != "code"` → 302 `…error=invalid_request&state=…` (:437). The error is `invalid_request`, not `unsupported_response_type`.
  3. Not signed in with the Identity cookie → **302** to `{SpaBaseUrl}{SpaLoginPath}?login_challenge=<opaque>` (`Auth/LoginChallenge.cs`). The challenge is a short-lived protected copy of the validated request parameters. The SPA sends it with `POST /account/login` and follows the returned `next`, which re-enters `/auth/authorize`.
  4. Signed in → generate and save a code bound to (client_id, userId, redirect_uri, challenge, method) (:183-184). Then **302** to `redirect_uri` with `code` and `state` merged into any existing query (:186-192).
- **Response:** always a redirect or an error. No JSON on success.
- **Status codes:**

| code | condition | body |
|---|---|---|
| 302 | success → `redirect_uri?code=…&state=…` | empty |
| 302 | not signed in → Identity login page | empty |
| 302 | missing or invalid response_type/state/PKCE params → `redirect_uri?error=…[&state=…]` | empty |
| 400 | redirect_uri unknown or not registered to client; client_id unparseable or unknown | JSON `{"error":"Invalid redirect_uri" \| "invalid_request" \| "unauthorised_client"}` (`GenerateBadRequest`, :569-576, also sets `Cache-Control: no-store`) |
| 500 | any exception (:194-198) | plain string `Unexpected error occured, try again later or if the issue persists, contact support` |

- **Caching:** `Cache-Control: no-store` (:167, :573).
- **Example:**
```http
GET /auth/authorize?client_id=3f2a9c1e-1111-4a7b-9c55-0a1b2c3d4e5f&redirect_uri=https%3A%2F%2Fapp.example.com%2Fsign-in-landing&response_type=code&state=xyz123&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256 HTTP/1.1
Host: api.example.com
Cookie: .AspNetCore.Identity.Application=CfDJ8...
```
```http
HTTP/1.1 302 Found
Location: https://app.example.com/sign-in-landing?code=Zk3...&state=xyz123
Cache-Control: no-store
```
- **Notes / quirks:**
  - The login `returnUrl` is assembled from **raw, un-encoded** parameter values (:176) and then URL-encoded once as a whole (:178). A `redirect_uri` or `state` that contains `&`, `=` or `#` is split or mangled when `/authorize` is re-entered after login. Use URL-safe `state` values, and use a redirect URI without a query string.
  - `state` is required, but it is not checked server-side for format or replay. CSRF protection via `state` is the client's job.
  - Because `/authorize` relies on the Identity cookie (`SameSite` Lax by framework default **[UNVERIFIED]**), SSO works on top-level navigations. Iframe or XHR use is not supported.

---

### `POST /auth/token`
- **Source:** `MyHub.VideoHosting.API/Controllers/AuthController.cs:202`
- **Auth:** anonymous. No client authentication (`ClientSecret` is never read). `Origin` must be a `ClientUrl` origin, otherwise `403 csrf_failed`; `X-CSRF` is not needed.
- **Body:** `application/x-www-form-urlencoded` (or multipart) — every parameter is `[FromForm]` (:202). A JSON body binds nothing, so `grant_type` is null → `400 {"error":"unsupported_grant_type"}`.

| name | type | required | notes |
|---|---|---|---|
| `grant_type` | string | yes | `authorization_code` or `refresh_token` (:37-38, :208-218) |
| `code` | string | for `authorization_code` | Code from `/authorize` |
| `redirect_uri` | string | for `authorization_code` | Must equal the client's registered `RedirectUri`. Ignored by the refresh grant, except in the exception handler (see quirks). |
| `client_id` | GUID string | yes | Validated for both grants |
| `code_verifier` | string | for `authorization_code` | PKCE verifier (S256) |

The refresh grant takes the refresh token **only from the `ltrt` cookie** (:348). A `refresh_token` form field is not read.

- **Behaviour — `authorization_code`** (`HandleAuthorizationCodeGrant`, :295-338):
  1. `ValidateRedirectUriAndClientId(redirect_uri, client_id, redirectsErrorsToClientApp:false)` (:297). Errors are returned as 400 JSON.
  2. `ValidateCodeAndCodeVerifier` → PKCE checks (:302, :408-424; see "PKCE").
  3. Load the user via the code (:311).
  4. Redeem the code: delete its row; if this request did not delete it (replay, or lost a concurrent race) → `400 {"error":"invalid_grant"}` (:315-319). Then admin → role `admin`; otherwise subscription re-sync, which mutates Identity roles (:321-324).
  5. Mint `stac` (1 h) and `ltrt` (8 h; starts a **new token family** — the user's other sessions stay alive, KAN-152). Set both cookies (:322-328).
  6. Return 200 with the token JSON.
- **Behaviour — `refresh_token`** (`HandleRefreshTokenGrant`, :340-383):
  1. `ValidateClientId(client_id)` (:342, :442-467). The client must parse as a GUID and exist. **`Guid.Empty` passes without lookup.** No redirect_uri check.
  2. `ltrt` cookie must be non-blank, else `400 "invalid refresh_token"` (plain string). Then `RotateRefreshToken` (KAN-152): unknown or expired → `400 "invalid refresh_token"`; already revoked (rotated/logged out) or lost a concurrent rotation of the same token → the whole family is revoked and the response is `400 {"error":"invalid_grant"}` (logged as a warning with a token fingerprint); otherwise only the presented token is revoked and a successor is issued in the same family with the family's original expiry.
  3. Load the user via the successor token. If the user is gone → `400 "invalid refresh_token"` (:353-356).
  4. Same role logic and `stac` as above; `ltrt` = the successor, cookie `Expires` = the family's absolute expiry (no sliding). The `aud` is the `client_id` sent in **this** request, because refresh tokens are not bound to a client.
- **Response 200** (anonymous object, :330-335 / :374-379):

| field | type | nullable | notes |
|---|---|---|---|
| `access_token` | string | no | Same JWT that is set in the `stac` cookie |
| `token_type` | string | no | `"Bearer"` |
| `expires_in` | number | no | `3600` (hard-coded) |

No `refresh_token`, `id_token` or `scope` is returned in the body. The refresh token is delivered only as the HttpOnly `ltrt` cookie.

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | success | token JSON above + `Set-Cookie: stac`, `Set-Cookie: ltrt` |
| 400 | unknown or missing `grant_type` | `{"error":"unsupported_grant_type"}` |
| 400 | code grant: redirect_uri not in DB or not the client's | `{"error":"Invalid redirect_uri"}` |
| 400 | client_id unparseable | `{"error":"invalid_request"}` |
| 400 | client_id unknown | `{"error":"unauthorised_client"}` |
| 400 | code grant: verifier missing, client mismatch, or non-S256 method | `{"error":"invalid_request"}` |
| 400 | code grant: code unknown, already redeemed, or expired, or verifier hash mismatch | `{"error":"invalid_grant"}` |
| 400 | code grant: user for the code not found (only reachable via the :326 branch, which see quirk) | `{"error":"server_error"}` |
| 400 | refresh grant: no `ltrt`, or `ltrt` unknown/expired, or user gone | **plain string** `invalid refresh_token` |
| 400 | refresh grant: `ltrt` already rotated or revoked (reuse; its family is now revoked), or lost a concurrent refresh of the same token (KAN-152) | `{"error":"invalid_grant"}` |
| 302 | any unhandled exception inside the grant handlers (:220-224) → `redirect_uri?error=server_error` | empty |
| 500 | an unhandled exception when `redirect_uri` is null or invalid: `RedirectToError` → `new UriBuilder(null)` throws inside the catch | Production: ProblemDetails (status, generic title, traceId; KAN-149); Development: exception page |

All JSON 400s come from `GenerateBadRequest` (:569-576): body `{"error":"…"}`, header `Cache-Control: no-store`.

- **Caching:** `Cache-Control: no-store` (:206).
- **Example (authorization_code):**
```http
POST /auth/token HTTP/1.1
Host: api.example.com
Origin: https://app.example.com
Content-Type: application/x-www-form-urlencoded

grant_type=authorization_code&code=Zk3...&redirect_uri=https%3A%2F%2Fapp.example.com%2Fsign-in-landing&client_id=3f2a9c1e-1111-4a7b-9c55-0a1b2c3d4e5f&code_verifier=dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk
```
```http
HTTP/1.1 200 OK
Cache-Control: no-store
Set-Cookie: stac=eyJhbGciOi...; expires=Thu, 01 Jan 2026 13:00:00 GMT; path=/; secure; samesite=lax; httponly
Set-Cookie: ltrt=Q8m2...; expires=Thu, 01 Jan 2026 20:00:00 GMT; path=/; secure; samesite=lax; httponly

{ "access_token": "eyJhbGciOi...", "token_type": "Bearer", "expires_in": 3600 }
```
- **Example (refresh_token):**
```http
POST /auth/token HTTP/1.1
Host: api.example.com
Origin: https://app.example.com
Content-Type: application/x-www-form-urlencoded
Cookie: ltrt=Q8m2...

grant_type=refresh_token&client_id=3f2a9c1e-1111-4a7b-9c55-0a1b2c3d4e5f
```
- **Notes / quirks:**
  - **Null dereference before the null check** (:321 vs :326): if `GetUserByAuthCodeAsync` returns null, `extractedUser.Role` throws first. The `400 server_error` branch is unreachable; the request goes to the catch → 302 `redirect_uri?error=server_error`.
  - **Refresh grant accepts any registered `client_id`** (or `Guid.Empty`) for any user's refresh token. It mints a token whose audience is that client.
  - A refresh grant without `redirect_uri` that hits an unexpected exception becomes a 500, because the catch tries to redirect to a null URI (:223, :552).
  - Concurrent refreshes of one `ltrt`: exactly one wins (concurrency-checked revoke). The loser gets `invalid_grant` and the family is revoked, ending that session. No grace window — single-flight refresh on the client (KAN-152).

---

### `POST /auth/logout`
- **Source:** `AuthController.Logout`, `MyHub.VideoHosting.API/Auth/AccountLogoutService.cs`
- **Auth:** anonymous, CSRF-protected: `Origin` must be a `ClientUrl` origin and `X-CSRF: 1` must be sent (KAN-229). Alias of `POST /account/logout`.
- **Query params / body:** none. A `returnPath` sent by an old client is ignored (KAN-250).
- **Behaviour:**
  1. Signs out the Identity session (application, external and partial-2FA cookies).
  2. If an `ltrt` cookie is present: revokes its whole token family in the DB (KAN-152) and deletes the cookie.
  3. If `stac` is present: deletes it.
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | always, also without any session | empty |
| 403 | `Origin` or `X-CSRF` missing or wrong | ProblemDetails `csrf_failed` |
| 415 | a body that is not JSON | ProblemDetails `unsupported_media_type` |

- **Notes:** `ltrt` is only revoked when sent. Other devices' families are untouched by logout (see "Refresh token").

---

## OAuth client storage and provisioning (reference)

- **Entity:** `OAuthClient` — `MyHub.VideoHosting.DAL/DAOs/OAuth/OAuthClient.cs:11-17`: `Id` (Guid, PK; DB default `gen_random_uuid()`), `ClientSecret` (string, unused), `RedirectUri` (string; exactly one per client), `AllowedScopes` (navigation).
- **Table:** `OAuthClients` (DbSet `MyHub.VideoHosting.DAL/Contexts/AppDbContext.cs:23`; model config :379-383; created in migration `MyHub.VideoHosting.DAL/Migrations/20260701200239_Initial_Postgres.cs:133-143`, all three columns `NOT NULL`).
- **Child table:** `AllowedScopes` (`MyHub.VideoHosting.DAL/DAOs/OAuth/AllowedScope.cs:9-15`: Id, Scope, OAuthClientId FK with cascade delete; AppDbContext.cs:24, :397-405; migration :364-380). Loaded into `OAuthClientDto` (ClientStore.cs:30-31) but never enforced.
- **Seeding:** **none in code.** `MigrateAndPopulateDatabase` (`MyHub.VideoHosting.DAL.Config/DALExtensions.cs:83-…`) migrates, seeds announcements, roles (`admin`, `subscriber`, `nonsubscriber`, :115-122), the admin user (:124-147), regulations and privacy policy (:149-164), and the showcase page. It does **not** insert `OAuthClients`. No migration inserts a client row either.
- **How a client is provisioned today:** by manual SQL. `deploy/RUNBOOK.md:35-44` documents `INSERT INTO "OAuthClients" ("Id","ClientSecret","RedirectUri") VALUES ('<CLIENT_ID guid>', '', '<redirect uri>')`. `deploy/staging/deploy-prospect.sh:29-36` does an upsert from env `CLIENT_ID` / `OAUTH_REDIRECT_URI`. `deploy/.env.example:28-33` states that the same GUID must be used in env `CLIENT_ID` (→ config `ClientId`, `deploy/docker-compose.yml:111`; the JWT audience check), in the frontend build (`REACT_APP_CLIENT_ID`), and in the `OAuthClients` row.
- **Admin UI / endpoint to add a client:** none. `IClientStore` / `ClientStore` expose only read methods (ClientStore.cs:19-81). No controller writes `OAuthClients`.
