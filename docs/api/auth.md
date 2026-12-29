# Authentication and authorization

The API is its own OAuth2 authorization server: Authorization Code + PKCE (S256), with the login UI in the SPA, over the `/account` JSON API (§7). This page covers the flow end to end. Per-endpoint request and response detail is in [endpoints/Auth.md](endpoints/Auth.md).

All paths are relative to the API repo root. `AuthController.cs` means `MyHub.VideoHosting.API/Controllers/AuthController.cs`.

---

## 1. Moving parts

| Piece | What it is | Source |
|---|---|---|
| `GET /auth/authorize` | Authorization endpoint. Redirects to the SPA login page with a `login_challenge` when there is no Identity session. | `AuthController.cs:160-198` |
| `POST /account/login` (+ `/2fa`, `/recovery`) | JSON sign-in called by the SPA login page (§7.5). | `Auth/AccountApi/AccountSignInController.cs` |
| `POST /account/register` | JSON self-registration (§7.6). See [gaps.md](gaps.md) (row 12). | `Auth/AccountApi/AccountRegistrationController.cs` |
| `POST /auth/token` | Token endpoint (`authorization_code`, `refresh_token`). Form-encoded. | `AuthController.cs:201-225` |
| `GET /auth/isAuthenticated?clientId=` | Session probe / "who am I". Side-effect-free on tokens: never refreshes, rotates or deletes `ltrt` (KAN-151). On success it re-syncs the Identity cookie. | `AuthController.cs:75-150` |
| `POST /auth/logout` | Revokes the refresh token and clears cookies. | `AuthController.cs:234-293` |
| userinfo / introspection / discovery / JWKS | **Do not exist.** `isAuthenticated` is the only user-info call. | Absence: no other routes in `AuthController.cs` |

## 2. Credentials

### 2.1 Cookies

| Cookie | Content | Lifetime | Flags | Set by | Source |
|---|---|---|---|---|---|
| `stac` | Access token (JWT, HS256) | `Expires` = now + 1 h. JWT `exp` is also now + 1 h. | HttpOnly, Secure, SameSite=Lax, **no Domain** (host-only on the API host), Path `/` (default) | API host, on `POST /auth/token` only | `AuthController.Token`, options `Auth/TokenCookies.cs`; `exp` `Services/OAuth/JwtGenerator.cs:30` |
| `ltrt` | Refresh token (opaque; 32 CSPRNG bytes as 43-char base64url, no padding) | `Expires` = now + 8 h; DB row also expires at 8 h | Same as `stac` | API host, same places | `AuthController.cs:327-328`, `:371-372`; `JwtGenerator.cs:39-48` |
| `.AspNetCore.Identity.Application` | ASP.NET Identity server session | Session cookie; persistent (14 days, framework default) with `rememberMe` on `POST /account/login` | HttpOnly, Secure, SameSite=Lax, host-only (no Domain), Path `/` (KAN-235, `IdentitySecuritySettings.ApplyCookie`) | API host: `POST /account/login*`, and `isAuthenticated` on every successful call | `Program.cs` (`ConfigureApplicationCookie`) |
| `Identity.TwoFactorUserId` | Partial sign-in between the password and the 2FA/recovery step | 5 min (framework default) | Same as the Identity cookie | `POST /account/login` when 2FA is on and the browser is not remembered | `IdentitySecuritySettings.Register` |
| `Identity.TwoFactorRememberMe` | "Remember this browser" for 2FA | 14 days (framework default) | Same as the Identity cookie | `POST /account/login/2fa` with `rememberBrowser: true` | `IdentitySecuritySettings.Register` |
| `.AspNetCore.Culture` | UI culture (`en-US` / `pl-PL`) | 1 year | Secure, SameSite=Lax, host-only on the **client** host, readable by JavaScript | The SPA, when the visitor picks a language | Read by `CookieRequestCultureProvider` (`Program.cs`) |

Note on the Identity cookies (KAN-235): the three Identity cookies are configured explicitly (HttpOnly, `SecurePolicy=Always`, SameSite=Lax, no Domain, Path `/`) and pinned by `AccountSignInTests`.

The JavaScript-readable cookies holding the OAuth `state` and the PKCE verifier are created by the current SPA, not by the API. Their names come from the SPA build variables `REACT_APP_STATE_COOKIE_NAME` / `REACT_APP_CODE_VERIFIER_COOKIE_NAME`. See [client-integration.md](client-integration.md).

### 2.2 Access-token claims (`JwtGenerator.cs:22-33`)

| Claim | Value |
|---|---|
| `nameid` | User id (Guid), **upper-cased** |
| `client_id` | Client id (Guid), upper-cased |
| `email` | Email, upper-cased |
| `role` | Exactly one of `admin`, `subscriber`, `nonsubscriber` (computed at mint time, `AuthController.cs:311-314`, `:357-360`) |
| `aud` | **The client id from the token request**, upper-cased |
| `iss` | `{scheme}://{host}{pathBase}` of the token request (`AuthController.cs:309-310`, `:362-363`) |
| `exp` | now + 1 h |

Signing key: config `JWTSecretKey`, at least 32 bytes, validated at startup (`Program.cs:177-180`; `JwtSigningKey.Create`). The value is never logged.

### 2.3 How the API accepts the access token

JwtBearer (`Program.cs:445-471`):
- Takes the token from the `stac` cookie when one is present (`Program.cs:462-470`). Otherwise it falls back to the standard `Authorization: Bearer <jwt>` header (framework default when `context.Token` is not set).
- Validates `iss == ApiUrl` (config, `Program.cs:453`) and `aud == ClientId` (config, case-insensitive, `Program.cs:457-458`), plus lifetime and signature.

Which scheme each endpoint uses:
- **JwtBearer:** almost every authenticated endpoint, including every viewer-facing one (comments, playback, profile, users, address, checkout, entitlements, announcements). See `grep "Authorize("` over `Controllers/`.
- **Identity cookie only:** `PUT /About` (`AboutController.cs:29`) and the multipart upload actions in `ProcessingController.cs:65`, `:255`, `:302`. All are admin-only.
- **Optional auth:** anonymous endpoints that read the user when a valid token is present. Comment list and playback mint authenticate "opportunistically"; see [endpoints/Comments.md](endpoints/Comments.md) and [playback.md](playback.md).

Unauthenticated or forbidden responses:
- JwtBearer: 401 / 403, empty body.
- Identity cookie: raw 401/403 for non-HTML `Accept`; HTML navigations get a 302 to the SPA login (`Auth/CookieChallengeRedirects.cs`).

---

## 3. The flow as implemented

```
SPA (client origin)                         API host
------------------------------------------------------------------------------------------
1. generate state + code_verifier;
   code_challenge = BASE64URL(SHA256(verifier))
2. top-level navigate ──────────────────────► GET /auth/authorize?client_id&redirect_uri&response_type=code
                                                   &state&code_challenge&code_challenge_method=S256
                                              validate redirect_uri + client_id (see §4)
                                              no Identity session → 302 {SpaBaseUrl}/account/login?login_challenge=…
                                              SPA: POST /account/login → Identity cookie + next → back to /auth/authorize
                                              302 → {redirect_uri}?code=…&state=…
3. verify state; POST /auth/token ──────────► grant_type=authorization_code, code, redirect_uri, client_id, code_verifier
   (credentials: include)                     Set-Cookie: stac (1 h), ltrt (8 h)
                                              200 {access_token, token_type:"Bearer", expires_in:3600}
4. GET /auth/isAuthenticated?clientId=… ───► validates stac (aud == clientId param), re-signs Identity cookie
                                              200 {isAuthenticated:true, email, userRole}
5. after ~1 h (stac gone or expired):
   GET /auth/isAuthenticated ─────────────────► 200 {isAuthenticated:false}; ltrt untouched
   POST /auth/token ──────────────────────────► grant_type=refresh_token, client_id (ltrt cookie)
                                              Set-Cookie: stac (1 h), ltrt (8 h, rotated)
```

### 3.1 `GET /auth/authorize` (`AuthController.cs:160-198`)
- Query: `client_id`, `redirect_uri`, `response_type`, `state`, `code_challenge`, `code_challenge_method`. Snake case.
- Sets `Cache-Control: no-store` (`:167`).
- Validation order (`ValidateAuthRequestParameters`, `:430-440`):
  1. `redirect_uri` and `client_id` (§4). These failures return **400 JSON** and do not redirect.
  2. Empty `response_type` → redirect `?error=unsupported_response_type`.
  3. Empty `state`, `code_challenge` or `code_challenge_method` → `?error=invalid_request`.
  4. `response_type != "code"` → `?error=invalid_request`.
- "Logged in" means the **Identity application cookie** (default authenticate scheme, `Program.cs:441`), not `stac` (`:174`).
- The login `returnUrl` is assembled from **unencoded** parameter values (`:176`). A `state` or `redirect_uri` containing `&` gets mangled after login. Use URL-safe `state` values.
- Success: 302 to `redirect_uri` with `code` and `state` added to its existing query (`:183-191`).
- Code lifetime: 1 minute (`DAL/Repositories/OAuth/AuthorizationCodeRepository.cs:42`). Codes are single-use (RFC 6749 §4.1.2): `/auth/token` deletes the code before minting tokens, and a second redemption gets `400 {"error":"invalid_grant"}` (KAN-148, see §3.2). `TokenCleanupWorker` purges expired, unredeemed codes every 30 s.

### 3.2 `POST /auth/token` (`AuthController.cs:201-225`)
**`Origin` is required** and must equal a `ClientUrl` origin, otherwise **403 `csrf_failed`** and no cookie is set or consumed. This stops login CSRF: a form on another site cannot sign a visitor in to the attacker's account. Browsers send `Origin` on every POST, and no non-browser client uses the endpoint. `X-CSRF` is not required.

`Content-Type: application/x-www-form-urlencoded` (RFC 6749 §4.1.3), fields `grant_type`, `code`, `redirect_uri`, `client_id`, `code_verifier`. Response headers carry the controller's `CacheControlHeader` (`:206`).

**`authorization_code`** (`HandleAuthorizationCodeGrant`, `:295-339`):
- Validates `redirect_uri`/`client_id` (§4).
- PKCE check (`DAL/Repositories/OAuth/ClientStore.cs:42-68`):
  - The code must belong to `client_id` (case-insensitive) and not be expired.
  - **Only `S256`** is accepted: `BASE64URL(SHA256(UTF8(verifier)))` must equal the stored challenge exactly. Any other method stored at `/authorize` (it accepts any non-blank method) fails here with `invalid_request`.
- Redemption (`AuthorizationCodeRepository.RedeemAuthorizationCodeAsync`, `:72-93`; called at `AuthController.cs:315`): the unexpired code row is deleted with a DELETE that must affect exactly one row. If another request already deleted it, EF raises `DbUpdateConcurrencyException` and this request gets `invalid_grant`. Of two concurrent exchanges of one code, exactly one gets tokens. A code that is unknown or already redeemed fails the PKCE lookup with `invalid_grant`.
- Tokens already issued for a code are **not** revoked when the code is replayed (RFC 6749 §4.1.2 SHOULD): refresh tokens carry no link to the code they came from, so this needs a schema change.
- Response: sets `stac` + `ltrt` and returns `{ "access_token": "<jwt>", "token_type": "Bearer", "expires_in": 3600 }` (`:330-335`).
- Errors: `400 {"error":"invalid_request"|"invalid_grant"|"unauthorised_client"|...}` via `GenerateBadRequest` (`:563-576`). An unexpected exception redirects to `redirect_uri?error=server_error` (`:219-224`).

**`refresh_token`** (`HandleRefreshTokenGrant`, `:341-388`):
- Needs `client_id` (any registered client, or the all-zero Guid, which skips lookup: `:526-540`).
- The refresh token is read **only from the `ltrt` cookie** (`:348`). There is no `refresh_token` form field.
- Mints a new `stac` and rotates `ltrt` inside its family (§3.3).
- A missing, unknown or expired `ltrt` → `400 "invalid refresh_token"` (plain string, unchanged).
- An already-rotated or revoked `ltrt` (reuse) → the token's whole family is revoked and the response is `400 {"error":"invalid_grant"}` (KAN-152).

### 3.3 How refresh works
- **Per-token rotation with token families (RFC 9700 §4.14.2, KAN-152).** Each `RefreshTokens` row has a `FamilyId` (`DAL/DAOs/OAuth/RefreshTokenDAO.cs`, migration `AddRefreshTokenFamily`). Logic: `Services/OAuth/RefreshTokenService.cs` (`GetNewRefreshToken`, `RotateRefreshToken`).
  - **Login** (`authorization_code` grant) starts a **new family**. The user's other families (other devices/browsers) stay alive, so several sessions per user coexist. The same login also deletes that user's rows whose absolute expiry has passed (housekeeping).
  - **Refresh** revokes **only the presented token** and issues its successor in the **same family**. The old row is kept, marked `IsRevoked`, so a later replay can be detected.
  - **Reuse**: presenting an already-rotated (or logged-out) token revokes the **whole family** and returns `400 {"error":"invalid_grant"}`. The legitimate holder of the latest successor is logged out too; that is intended (RFC 9700: the server cannot tell attacker from victim). Other families of the same user are unaffected.
  - **Absolute lifetime: 8 h per family, no sliding.** A successor inherits the family's original `Expires`, and the `ltrt` cookie's `Expires` is set to the same instant. A user who logged in 8 h ago must log in again however active they were. (Before KAN-152 every refresh issued a fresh 8 h token, so the window slid.)
  - **Concurrent refreshes of one token**: the revoke is a concurrency-checked `UPDATE ... WHERE "IsRevoked" = false` (`IsRevoked` is an EF concurrency token, `AppDbContext.cs`). Exactly one request wins and gets the successor; the loser is treated as **reuse**, so the family is revoked and that session ends. **There is no grace window. Single-flight your refresh** (one in-flight refresh per tab/app, others wait for its result). A ≤10 s grace window that returns the already-issued successor was considered and not implemented: it needs the successor's plaintext token linked to its predecessor (an extra column) and widens the window in which a stolen token is accepted.
  - Existing rows at migration time each became their own family (`FamilyId = Id`), so sessions issued before KAN-152 survived the deploy and keep their original expiry.
- **Expiry alignment.** The `stac` cookie's `Expires` equals the JWT `exp` (both 1 h). In practice the browser drops the cookie at the moment the token expires, so the API usually sees **no** `stac` rather than an *expired* one. That changes behaviour:
  - `isAuthenticated` is a **side-effect-free probe** (KAN-151). No `stac`, an unreadable `stac`, or an expired `stac` → `200 {isAuthenticated:false}`, and **no cookie is set or deleted** — `ltrt` stays valid (`AuthController.cs:108-114`, `:141-149`). There is **no inline refresh**. Refresh happens only when the client calls `POST /auth/token` with `grant_type=refresh_token` (RFC 6749 §6). A client that gets `isAuthenticated:false` should try one refresh grant; only a `400` from that means the session is really over. (Before KAN-151 the no-`stac` branch deleted `ltrt`, so every user was silently logged out after 1 h.)
  - Anonymous endpoints that authenticate opportunistically (comment list, playback mint) see an anonymous caller after 1 h and do **not** return 401. A client must refresh proactively, using `expires_in` (3600) from the token response, rather than relying only on 401.
- `isAuthenticated` with an invalid signature, issuer or audience (a tampered or foreign token, not an expired one): deletes both cookies and returns `401 {isAuthenticated:false}` (`:115-125`). Unchanged by KAN-151.
- Logout revokes the **family** of the presented `ltrt` (`RefreshTokenRepository.RevokeRefreshTokenFamily`). Other devices stay signed in.

### 3.4 Logout (`AuthController.Logout`, `Auth/AccountLogoutService.cs`)
`POST /auth/logout`. Anonymous, no antiforgery tokens, but CSRF-protected since KAN-229: `Origin` must be a `ClientUrl` origin and the request must carry `X-CSRF: 1`, otherwise **403 `csrf_failed`**; a body other than JSON is 415 (see §7.1). New SPA code should call `POST /account/logout` (§7.5).

What it does — since KAN-235 one shared implementation, `IAccountLogoutService`, used by `POST /auth/logout` and `POST /account/logout`:
- Signs out the Identity session (application, external and partial-2FA cookies). The "remember this browser" 2FA cookie is kept.
- Revokes the presented `ltrt`'s whole family (this session only, other devices keep theirs) and deletes the `ltrt` cookie; deletes `stac` (Secure, SameSite=Lax).

`POST /auth/logout` returns an **empty 200**. It used to answer `redirectTo={ClientUrl}{returnPath}`; since KAN-250 a `returnPath` is ignored and the client navigates on its own.

---

## 4. `client_id` and `redirect_uri` validation

Steps in order (`AuthController.cs:465-546`, `DAL/Repositories/OAuth/ClientStore.cs`):
1. `redirect_uri` must exactly equal (case-sensitive, ordinal) the `RedirectUri` of **some** row in `OAuthClients`. Check: `ClientStore.IsRedirectUriPresentInDatabase`, `ClientStore.cs:35-40`. Failure → `400 "Invalid redirect_uri"`.
2. `client_id` must parse as a Guid and exist in `OAuthClients` (`:526-540`). Failure → `400 {"error":"invalid_request"}` or `400 {"error":"unauthorised_client"}`. **The all-zero Guid skips the lookup and passes** (`:534`).
3. `redirect_uri` must equal **that client's** single `RedirectUri` (`ClientStore.WasRedirectUriRegisteredToClient`, `ClientStore.cs:70-81`). Failure → `400 "Invalid redirect_uri"`.
4. `ClientSecret` and `AllowedScopes` are **never checked**. There is no `scope` parameter. Every client is a public PKCE client.

There is exactly **one redirect URI per client** (a single column, no list).

---

## 5. Registering a second OAuth client (new client app on another domain)

### 5.1 Storage
- Table `OAuthClients`, entity `DAL/DAOs/OAuth/OAuthClient.cs:11-17`, columns:
  - `Id` uuid PK
  - `ClientSecret` text NOT NULL, unused
  - `RedirectUri` text NOT NULL
- Child table `AllowedScopes`: `Id`, `Scope`, `OAuthClientId`, cascade (`DAL/Contexts/AppDbContext.cs:379-405`). It is not enforced.
- **No seed in code.** `MigrateAndPopulateDatabase` seeds roles, the admin user, regulations and pages, not clients. No migration inserts a client.
- **No admin UI and no API endpoint** creates or edits clients. `ClientStore` is read-only.
- Rows are created today only by hand-run SQL:
  - `deploy/RUNBOOK.md:35-44`
  - the upsert in `deploy/staging/deploy-prospect.sh:29-36`

### 5.2 Steps — what works today and what does not

**Step 1: insert the client row.** Run this against the instance's Postgres. Do not run it against production without an explicit decision.
```sql
INSERT INTO "OAuthClients" ("Id","ClientSecret","RedirectUri")
VALUES ('<NEW-GUID>', '', 'https://newclient.example.com/callback');
```
With only this, `/auth/authorize` and `/auth/token` succeed for the new client.

**Step 2: allow its origin in CORS.** Append the new origin to config `ClientUrl` (env `CLIENT_URL`, comma- or semicolon-separated; `Program.cs:141-150`). Development CORS is hard-coded to `https://localhost:44495` (`Program.cs:152-156`).

Side effects of putting a list in `ClientUrl`:
- **CTA link base:** `ClientUrl` is split, and the first entry is the base (`Program.cs:265-267`).
- **Stripe checkout return URLs:** built from the raw value (`StripePaymentProviderBase.cs:47`; see [endpoints/StripeCheckout.md](endpoints/StripeCheckout.md)). A multi-origin value breaks the return URLs.

**Step 3 is the blocker: the token audience.** `stac` is minted with `aud = <requesting client_id>` (`JwtGenerator.cs:33`). JwtBearer accepts **only** `aud == config ClientId` (`Program.cs:176`, `:457-458`), and that config holds one value.

So a token issued to `<NEW-GUID>`:
- passes `isAuthenticated?clientId=<NEW-GUID>`, which validates against the query parameter (`AuthController.cs:87-88`);
- gets **401 from every JwtBearer endpoint**.

Two ways out, both outside this docs task:
- **(a) Code change.** Accept several audiences, for example `ValidAudiences` from a list config key. Then insert the row as in step 1. **Not implemented.**
- **(b) Reuse the existing `ClientId`.** The new app would also have to reuse that client's **single** `RedirectUri`, which is on the current client's domain. Not workable for a different domain without changing that row, and changing it breaks the current client.

### 5.3 Cross-site constraints for a client on a different registrable domain
- `stac`/`ltrt` are host-only cookies on the API host with SameSite=Lax. A client on **another site** never gets them attached to `fetch`, whatever `credentials` says.
- Mitigation available **without code changes**:
  - keep `access_token` from the `/auth/token` response body in memory;
  - send `Authorization: Bearer` (accepted when no `stac` cookie is sent, §2.3). **Needs a code change since KAN-229:** `Authorization` must be added to the CORS header allowlist (`AccountApiExtensions.AllowedHeaders`), otherwise the preflight fails.
- Refresh still needs the `ltrt` cookie (`AuthController.cs:348`). Without it, the user re-runs `/auth/authorize`. That is a top-level navigation, so the API-host Identity cookie (Lax) is sent and the user is not prompted if the Identity session is still alive.
- Hosting the new client on a sibling subdomain of the API (same registrable domain) makes the cookies same-site. The current production layout (`myhub.com.pl` / `api.myhub.com.pl`, `deploy/.env.example:4-8`) relies on that.

---

## 6. Roles and policies
- Roles seeded: `admin`, `subscriber`, `nonsubscriber` (`DAL/.../DALExtensions.cs:115-122`).
- The token carries one role, decided at mint time. Admin is detected by `IsAdminRole` (`AuthController.cs:311`); otherwise `CheckSubscriptionStatus` (`:391-406`) chooses subscriber or nonsubscriber, and also rewrites the user's Identity roles.
- The role in a token can be up to 1 h stale. `ContentAccessResolver` re-reads admin status from the DB (see [playback.md](playback.md)).
- Policy `RoleNames.AdminPolicy` = role `admin` (`Program.cs:505-506`). Several controllers use literal role lists instead (`"admin,ADMIN"`, `"Admin,admin,ADMIN"`, `"admin,ADMIN,creator,CREATOR"`); see each endpoint file.
- The Hangfire dashboard `/hangfire` is gated by `HangfireDashboardAuthorizationFilter` (`Program.cs:544-547`).

---

## 7. `/account` JSON API: common rules and error codes (KAN-229, RR-API-11)

The only account API (it replaced the Razor Identity pages, removed in KAN-250; design: razor-removal §2.2-2.3). Always mapped. This section covers the rules every `/account` endpoint shares; the endpoints themselves are documented as they land (RR-API-13..17). Source: `MyHub.VideoHosting.API/Auth/AccountApi/`.

### 7.1 Route group

| Rule | Behaviour | Source |
|---|---|---|
| CSRF (non-GET only) | 1. `Origin` present and exactly equal to a `ClientUrl` origin (scheme, host and port; a sibling subdomain such as `https://evil.<domain>` does not match; `null` does not match). 2. Header `X-CSRF: 1`. Either failure → **403 `csrf_failed`**. Also applied to every other cookie-authorized write of the API ([README.md](README.md#cors-and-credentials)); `POST /auth/token` checks only `Origin` (§3.2). | `RequireSpaOriginAttribute.cs` |
| JSON only | `[Consumes("application/json")]`: a body of any other type (form-urlencoded, multipart, text/plain) → **415 `unsupported_media_type`**. A request without a body may omit `Content-Type`. | `AccountApiControllerBase.cs` |
| No antiforgery tokens | Deliberate: they are bound to the user and change at sign-in (the #118 failure class: a double-submitted login form). Layers 1-2 plus JSON-only cover a same-site, CORS-restricted API. | design §2.3 |
| Caching | Every response under `/account` (success, error, 404, 500) has `Cache-Control: no-store`. | `AccountApiExtensions.UseAccountApiResponses` |
| CORS | See [README.md, CORS and credentials](README.md#cors-and-credentials). The SPA must send `credentials: "include"`, `Content-Type: application/json` and `X-CSRF: 1`. | `AccountApiExtensions.AddMyHubCors` |

### 7.2 Error shape

Every error is RFC 9457 ProblemDetails, `Content-Type: application/problem+json`:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "One or more validation errors occurred.",
  "status": 400,
  "traceId": "00-...",
  "code": "validation_failed",
  "errors": { "password": ["PasswordTooShort", "PasswordRequiresDigit"] }
}
```

- `code` is the stable machine key; the SPA maps it to localized copy. Never parse `title`.
- `errors` (optional) is `{field: [code, ...]}`. Identity password-policy failures pass through as their Identity codes (`PasswordTooShort`, `PasswordRequiresDigit`, `PasswordRequiresLower`, `PasswordRequiresUpper`, `PasswordRequiresNonAlphanumeric`, `PasswordRequiresUniqueChars`) in `errors.password` (`AccountProblems.PasswordPolicyFailed`).
- `traceId` correlates with the server log.
- Errors the framework produces without a body (415 from `[Consumes]`, routing 404/405, auth challenges) are turned into the same shape with a generic `code` (`UseAccountApiResponses`). Requests whose `Accept` excludes JSON keep the bare status.

### 7.3 Code catalogue

Codes are a public contract: add new ones, never rename or reuse one. Constants: `AccountErrorCodes.cs`.

| `code` | Status | Meaning |
|---|---|---|
| `invalid_credentials` | 401 | Unknown email, wrong password, or locked-out account. Identical body in all three cases (no enumeration). |
| `email_not_confirmed` | 403 | Returned only after the password verified. |
| `invalid_two_factor_code` | 401 / 400 | Wrong TOTP code (sign-in: 401; authenticator setup verify: 400). |
| `two_factor_session_expired` | 401 | No or expired partial-auth (`Identity.TwoFactorUserId`) cookie. |
| `invalid_recovery_code` | 401 | Wrong or already used recovery code. |
| `validation_failed` | 400 | Request validation failed; details in `errors` (incl. `errors.password`). |
| `disposable_email` | 400 | Registration with a disposable-inbox domain (KAN-90). |
| `invalid_or_expired_link` | 400 | Email-confirmation / reset / email-change code invalid or expired (also for an unknown email on reset). |
| `login_challenge_invalid` | 400 | `loginChallenge` tampered with, expired, or its client/redirect no longer registered. |
| `csrf_failed` | 403 | `Origin` missing / not allowed, or `X-CSRF: 1` missing (§7.1). |
| `rate_limited` | 429 | Rate limit hit; `Retry-After` header is set. |
| `incorrect_password` | 400 | Step-up `currentPassword` wrong (manage endpoints). |
| `two_factor_not_enabled` | 400 | Recovery codes requested while 2FA is off. |
| `email_unchanged` | 400 | Change-email to the current address. |

Generic codes, filled in when the framework produced the error and no domain code applies:

| `code` | Status |
|---|---|
| `bad_request` | 400 without field errors |
| `unauthorized` | 401 |
| `forbidden` | 403 |
| `not_found` | 404 |
| `method_not_allowed` | 405 |
| `unsupported_media_type` | 415 |
| `server_error` | 5xx |

Problems outside `/account` are unchanged: they carry no `code` and no `no-store`.

### 7.4 Rate limiting (KAN-233, RR-API-12)

Two layers, both fixed-window, both configured like KAN-182: `RateLimiting:<Policy>:{PermitLimit,WindowSeconds}` (env `RateLimiting__AccountLogin__PermitLimit`, ...). Non-positive values stop the container at startup. Source: `Composition/RateLimitingExtensions.cs`, `Composition/AccountKeyRateLimiter.cs`.

**Per client IP** — middleware policies, attached to the actions with `[EnableRateLimiting(...)]`. The client IP is the address after `UseForwardedHeaders()`: the `X-Forwarded-For` hop only when the peer is a trusted proxy (KAN-183, `AddTrustedForwardedHeaders`), the socket peer otherwise, so a client cannot choose its bucket.

| Policy | Endpoints | Default |
|---|---|---|
| `AccountLogin` | `POST /account/login` | 10 / 60 s |
| `Account2fa` | `POST /account/login/2fa`, `/account/login/recovery` | 10 / 60 s |
| `AccountRegister` | `POST /account/register` | 5 / 600 s |
| `AccountEmail` | `POST /account/forgot-password`, `/account/resend-confirmation` | 5 / 600 s |
| `AccountReset` | `POST /account/reset-password` | 10 / 600 s |
| `AccountConfirm` | `POST /account/confirm-email`, `/account/confirm-email-change` | 20 / 600 s |
| `AccountSession` | `GET /account/session` | 60 / 60 s |
| `AccountLogout` | `POST /account/logout` | 30 / 60 s |

**Per account key** — taken **inside the handler** through `AccountKeyRateLimiter`, after binding and before any account lookup (partition functions are synchronous and cannot read a JSON body). Email keys are a SHA-256 of the normalized **submitted** email (trimmed, NFC, upper-invariant); there is no existence check, so an existing and a non-existing address behave identically and the limiter cannot be used for enumeration.

| Policy | Key | Endpoints | Default |
|---|---|---|---|
| `AccountLoginPerEmail` | submitted email | `POST /account/login` | 10 / 900 s |
| `AccountRegisterPerEmail` | submitted email | `POST /account/register` | 3 / 3600 s |
| `AccountEmailPerEmail` | submitted email (one bucket for both) | `POST /account/forgot-password`, `/account/resend-confirmation` | 3 / 3600 s |
| `Account2faPerUser` | partial-auth user id (`Identity.TwoFactorUserId`) | `POST /account/login/2fa`, `/account/login/recovery` | 5 / 300 s |
| `AccountManage` | signed-in user id | password-checking `/account/manage/*` endpoints | 10 / 600 s |

Handler pattern: `if (!_keyLimiter.TryAcquireForEmail(RateLimitingExtensions.AccountLoginPerEmail, request.Email, out var retryAfter)) return RateLimited(retryAfter);` (`AccountApiControllerBase.RateLimited`).

Both layers answer **429** `application/problem+json` with `code: "rate_limited"`, `Retry-After` (whole seconds) and `Cache-Control: no-store` (`RateLimitingExtensions.WriteTooManyRequestsAsync`).

Known limitation: every bucket lives in process memory — per process, reset by a restart (also a redeploy). Acceptable with one API process per instance; a shared store (Redis) is only needed if the API is scaled horizontally.

### 7.5 Sign-in endpoints (KAN-235, RR-API-13)

Source: `Auth/AccountApi/AccountSignInController.cs`, `Services/IdP/AccountSignInService.cs`, `Services/IdP/AccountLockoutAlerts.cs`, `Auth/AccountLogoutService.cs`. Tests: `IntegrationTests/AccountSignInTests.cs`.

No endpoint returns a token (no ROPC). Tokens are issued only through `GET /auth/authorize` → code → `POST /auth/token` with PKCE (§3). `loginChallenge` is accepted on every sign-in request but not yet acted on: `next` is always `null` until RR-API-14, so the SPA starts its normal `login()` PKCE flow after `signed_in` and gets SSO through the new Identity cookie.

| Method & route | Request | Responses |
|---|---|---|
| `GET /account/session` | — | 200 `{authenticated, email?, twoFactorPending, emailConfirmed?}`. `email` and `emailConfirmed` only when `authenticated`. `twoFactorPending` = a valid `Identity.TwoFactorUserId` cookie. |
| `POST /account/login` | `{email, password, rememberMe, loginChallenge?}` | 200 `{status:"signed_in", next:null}` · 200 `{status:"two_factor_required"}` · 401 `invalid_credentials` (unknown email, wrong password, locked out: identical body) · 403 `email_not_confirmed` (only after the password verified) · 400 `validation_failed` (field missing) · 429 |
| `POST /account/login/2fa` | `{code, rememberMe, rememberBrowser, loginChallenge?}` | 200 `signed_in` · 401 `invalid_two_factor_code` (wrong code, or account locked) · 401 `two_factor_session_expired` (no or expired partial cookie) · 429 |
| `POST /account/login/recovery` | `{recoveryCode, loginChallenge?}` | 200 `signed_in` · 401 `invalid_recovery_code` (wrong, already used, or account locked) · 401 `two_factor_session_expired` · 429 |
| `POST /account/logout` | `{}` | 204. Same logic as `POST /auth/logout` (§3.4); succeeds with or without a session. |

**Login algorithm.**
1. Per-IP (`AccountLogin`) and per-email (`AccountLoginPerEmail`) limits (§7.4).
2. `FindByEmailAsync` on the trimmed email. Not found → a dummy `IPasswordHasher.VerifyHashedPassword` against a fixed hash (comparable timing), then 401 `invalid_credentials`.
3. Already signed in (Identity cookie) as the same user → 200 `signed_in` without any other work (idempotent double submit; replaces `SignedInAntiforgeryRecoveryAttribute` for the SPA).
4. `SignInManager.PasswordSignInAsync(user, password, rememberMe, lockoutOnFailure: true)`: `CheckPasswordSignInAsync` with lockout **on**, then the framework's 2FA decision. 2FA on and browser not remembered → partial cookie `Identity.TwoFactorUserId` + `two_factor_required`; otherwise the Identity cookie (persistent with `rememberMe`) + `signed_in`.
5. The framework rejects an unconfirmed account (`NotAllowed`) **before** it verifies the password. The service therefore verifies it itself: correct → 403 `email_not_confirmed`; wrong → counted as a failed attempt and 401 `invalid_credentials`. A locked account is always 401 `invalid_credentials`, even with the correct password.

The 2FA and recovery steps take a per-user permit (`Account2faPerUser`, keyed on the partial-auth user) and their failures count toward the same lockout.

**Lockout** (`Auth/IdentitySecuritySettings.cs`). Explicit and configurable: `Auth:Lockout:MaxFailedAccessAttempts` (env `Auth__Lockout__MaxFailedAccessAttempts`, default **5**) failures lock the account for `Auth:Lockout:LockoutMinutes` (default **5**). Non-positive values stop startup. Failures counted: `/account` password, 2FA code, recovery code.

**Lockout notifications** (`AccountLockoutAlerts`). Raised on the transition into the locked state (not for attempts rejected while already locked) and at most once per lockout window (in-memory ledger, per process):
- every account: one "account temporarily locked" email to the account's own address;
- an account in the `admin` role (`RoleNames.Admin`), additionally: a log entry at **Warning** with `EventId(4101, "AdminAccountLockedOut")` carrying the user id, client IP and lockout end (never the email or password), and one alert email to `AdminEmail` (env `ADMIN_EMAIL`) through `Templates/EmailTemplate.cshtml`. When the admin's own address is `AdminEmail`, only the alert is sent.
- Mail is sent off the request path, so the attempt that locks an account is not slower than one against an unknown email.
- The same hook will cover step-up password failures when the manage endpoints land (RR-API-16/17).

**Lockout-DoS trade-off (accepted).** Anyone who knows an account's email can keep it locked by sending 5 wrong passwords every 5 minutes; the per-email limiter only slows this down. This is accepted because lockout bounds online password guessing per account, while without it guessing would be bounded only by the per-IP limiter, which a botnet defeats. Mitigations: the per-email limiter (10 per 15 min), the user's lockout email, the admin alert (log event 4101 + email) and the configurable thresholds. If an admin account is being targeted, the operator can raise `Auth__Lockout__MaxFailedAccessAttempts` or shorten `Auth__Lockout__LockoutMinutes` for that instance.

### 7.6 Registration and email confirmation (KAN-236, RR-API-15)

Source: `Auth/AccountApi/AccountRegistrationController.cs`, `Auth/AccountApi/AccountEmailDispatcher.cs`. Tests: `Tests/IdP/AccountRegistrationControllerTests.cs`, `IntegrationTests/AccountRegistrationTests.cs`. Replaces the `Register`, `ConfirmEmail` and `ResendEmailConfirmation` Razor pages (which stay until Phase 4).

| Method & route | Request | Responses |
|---|---|---|
| `POST /account/register` | `{email, password, loginChallenge?}` | **202** `{status:"check_email"}` for every valid request, **including an email that already has an account**: then nothing is created and the owner gets an "already registered" notice instead of an activation link · 400 `disposable_email` (KAN-90; `errors.email`) · 400 `validation_failed` (missing/malformed field; Identity password-policy codes in `errors.password`; Identity user-name rules in `errors.email`) · 429 |
| `POST /account/confirm-email` | `{userId, code}` (both from the emailed link) | 200 `{status:"confirmed"}`, idempotent (a valid code for an already confirmed account is 200 again) · 400 `invalid_or_expired_link` (unknown user, malformed, wrong or expired code) · 429 |
| `POST /account/resend-confirmation` | `{email}` | **202** `{status:"check_email"}` always. A mail goes out only when the account exists **and** is unconfirmed. · 400 `validation_failed` (missing/malformed email) · 429 |

No enumeration (design §1.5 F4):
- `register` and `resend-confirmation` return byte-identical bodies for existing and unknown emails. The two 400s depend only on the input (the password, the email **domain**): a weak password is a 400 for a taken and a free address alike, because the policy is checked before the lookup.
- Mail is sent **off the request path** (`IAccountEmailDispatcher`, a fresh DI scope on the thread pool), so the response time does not show whether a mail was sent. The "already registered" branch also runs one password hash, to match the hashing done by account creation.
- A send failure is still 202, logged at Error level with the mail purpose (`account-activation`, `already-registered`), never the address. The account stays (F8); the owner can use `resend-confirmation`.

Other details:
- New accounts get the `nonsubscriber` role.
- The activation link comes from `IAccountLinkBuilder.ConfirmEmail` (SPA `/account/confirm-email?userId=&code=`).
- The Stripe customer is created best effort on the **first** confirmation only. A failure is logged and the response is still 200. The former Razor page created it on every click of the link, and `CreateStripeCustomer` is not idempotent, so a second click created a duplicate customer.
- `loginChallenge` is accepted and not yet acted on (RR-API-14).
- The "already registered" notice goes through `EmailTemplate.cshtml`. Its copy is English only for now, like the existing activation mail and the KAN-235 lockout notice.

### 7.7 Password reset (KAN-237, RR-API-16)

`AccountPasswordController`. Replaced the `ForgotPassword` / `ResetPassword` Razor pages.

| Route | Request | Responses | Rate limit |
|---|---|---|---|
| `POST /account/forgot-password` | `{email}` | **202** `{status:"check_email"}` always (unknown, unconfirmed and confirmed alike, byte-identical) · 400 `validation_failed` (missing/malformed email) · 429 | `AccountEmail` (IP) · `AccountEmailPerEmail` |
| `POST /account/reset-password` | `{email, code, password}` | **204** · 400 `invalid_or_expired_link` (unknown email, malformed / wrong / reused / expired code) · 400 `validation_failed` (missing fields; password-policy codes in `errors.password`) · 429 | `AccountReset` (IP) |

- **forgot-password** mails a link only to an existing, **confirmed** account. The link comes from `IAccountLinkBuilder.ResetPassword` (`{SpaBaseUrl}/account/reset-password?code=`). The mail goes out off the request path (`IAccountEmailDispatcher`), so SMTP latency does not reveal whether the account exists; a send failure is logged, the answer is still 202. Subject and intro reuse the localized `ForgotPasswordEmail*` strings.
- **reset-password** takes `code` exactly as it appears in the link (base64url). The code is verified **before** the password policy: a weak password with a wrong code is `invalid_or_expired_link`, so the policy cannot be used to probe accounts. A policy failure does not consume a valid code.
- **On success** (`IAccountPasswordResetService`): `ResetPasswordAsync` (rotates the security stamp, so the code and any other outstanding reset code stop working), `ResetAccessFailedCountAsync`, `SetLockoutEndDateAsync(null)`, then `IRefreshTokenService.RevokeAllForUser`: every refresh-token family of the user (every device) is revoked. Rows are kept, so a later refresh with an old `ltrt` is rejected by `/auth/token` as reuse (400 `invalid_grant`). Already-issued `stac` access tokens are not revoked; they expire on their own (§3.3).

### 7.8 Account management (KAN-239, RR-API-17)

`AccountManageController`. Replaced the `Account/Manage/*` Razor pages and `ConfirmEmailChange`.

**Auth.** The Identity application cookie (the IdP session; `/auth/isAuthenticated` re-syncs it from `stac`). `RequireAccountSessionAttribute` answers a missing/invalid session with **401** `unauthorized` ProblemDetails, also for an HTML navigation (never the cookie handler's redirect). A `stac` JWT alone is not a session here. Only `POST /account/confirm-email-change` is anonymous.

**Step-up.** change-email, 2FA disable / reset / recovery codes, personal data and delete take `currentPassword`; change-password has it by nature. A wrong one is 400 `incorrect_password` and counts toward lockout exactly like a failed sign-in (same lockout email and admin alert, §7.5). A locked-out account is refused with the same 400 even when the password is right; a correct check resets the failure count.

**Rate limit.** Every password- or code-checking endpoint (the step-up ones, change-password and `2fa/authenticator/verify`) takes a permit from the per-user `AccountManage` bucket (default 10 per 10 min, one bucket per user shared by all of them) before anything is checked → 429 `rate_limited` + `Retry-After`.

| Route | Request | Responses |
|---|---|---|
| `GET /account/manage/profile` | — | 200 `{email, emailConfirmed, phoneNumber, hasPassword, twoFactorEnabled}` |
| `PUT /account/manage/profile` | `{phoneNumber}` | 204 (null/blank clears it) · 400 `validation_failed` |
| `POST /account/manage/change-password` | `{currentPassword, newPassword}` | 204: sign-in cookie refreshed, every refresh-token family of the user **except the current `ltrt`'s** revoked (`IRefreshTokenService.RevokeOtherFamilies`; no/unknown `ltrt` → all revoked) · 400 `incorrect_password` · 400 `validation_failed` (policy codes in `errors.password`) · 429 |
| `POST /account/manage/change-email` | `{newEmail, currentPassword}` | **202** `{status:"check_email"}` for any new address: a free one gets the confirmation link (`IAccountLinkBuilder.ConfirmEmailChange`), one that already has an account gets an "account exists" notice instead and nothing changes (identical response, no enumeration) · 400 `email_unchanged` · 400 `incorrect_password` · 429 |
| `POST /account/confirm-email-change` | `{userId, email, code}` | 200 `{status:"confirmed"}`: email **and** user name change; the cookie is refreshed only for a browser already signed in as that user (the link never signs anyone in) · 400 `invalid_or_expired_link` (unknown user, malformed / wrong / reused / expired code, address taken meanwhile) · 429 (`AccountConfirm`, IP) |
| `POST /account/manage/send-verification-email` | `{}` | 202 `{status:"check_email"}`; mails a new activation link only while the address is unconfirmed (`AccountEmail`, IP) |
| `GET /account/manage/2fa` | — | 200 `{enabled, recoveryCodesLeft, browserRemembered}` |
| `POST /account/manage/2fa/authenticator` | `{}` | 200 `{sharedKey, authenticatorUri}`. Creates a key only if the user has none; never resets an existing one. The `otpauth://` issuer is `WebsiteName` (fallback `MyHub`). |
| `POST /account/manage/2fa/authenticator/verify` | `{code}` | 200 `{recoveryCodes: string[] \| null}`: 2FA enabled; 10 codes only when the user had none · 400 `invalid_two_factor_code` · 429 |
| `POST /account/manage/2fa/disable` | `{currentPassword}` | 204 · 400 `incorrect_password` · 429 |
| `POST /account/manage/2fa/authenticator/reset` | `{currentPassword}` | 204: 2FA disabled, new key, cookie refreshed · 400 `incorrect_password` · 429 |
| `POST /account/manage/2fa/recovery-codes` | `{currentPassword}` | 200 `{recoveryCodes}` (new set, the old one stops working) · 400 `two_factor_not_enabled` · 400 `incorrect_password` · 429 |
| `POST /account/manage/2fa/forget-browser` | `{}` | 204, the `Identity.TwoFactorRememberMe` cookie is deleted |
| `POST /account/manage/personal-data` | `{currentPassword}` | 200 `application/json`, `Content-Disposition: attachment; filename=PersonalData.json` · 400 `incorrect_password` · 429 |
| `POST /account/manage/delete` | `{currentPassword}` | 204: user deleted, Identity cookies signed out, `stac`/`ltrt` deleted · 400 `incorrect_password` · 429 |

- **Recovery codes** appear in exactly one response (verify or recovery-codes), like everything under `/account` with `Cache-Control: no-store`, and can never be read back (only the count).
- **Personal data** is a JSON object of strings: `Id`, `UserName`, `Email`, `EmailConfirmed`, `PhoneNumber`,
  `PhoneNumberConfirmed`, `TwoFactorEnabled` (`True`/`False`), `CreatedAtUtc`, `EmailConfirmedAtUtc`, `LastSignInAtUtc`
  (ISO 8601 UTC or `null`), plus `<provider> external login provider key` per external login. It never carries a secret:
  no authenticator key, recovery code, password hash, security or concurrency stamp, or token.
- **Delete** runs `IAccountDeletionService`: delete the cooling-off Hangfire job, cancel the Stripe subscriptions and delete the Stripe customer (best effort, logged), refund a subscription order that has not started yet, delete every refresh token, delete the user. Fix found while extracting it: a user **without** a Stripe customer id no longer reaches Stripe at all. Before, the subscription list ran with no `Customer` filter, i.e. over every subscription of the account, and the loop cancelled each of them.
- **Address** stays on `GET/PUT /Address`. **External logins** are not ported (none configured).
