# MyHub API reference

Reference for building a **new, separate client app** against the MyHub backend (`MyHub.VideoHosting.API`, ASP.NET Core on `net10.0`; `MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj:4`).

The code on branch `dev` is the source of truth:
- `file:line` references are repo-relative.
- Anything that could not be confirmed from code is marked **[UNVERIFIED]**, with the reason.

## Contents

| Document | What it covers |
|---|---|
| [auth.md](auth.md) | OAuth2 Authorization Code + PKCE flow, cookies, refresh, `redirect_uri` validation, registering a second client |
| [playback.md](playback.md) | Minting a signed HLS URL, the access decision order, 401/403 semantics, the media Worker, renditions |
| [public-config.md](public-config.md) | Every field of `GET /Settings/public`: PaymentMode, branding, entry notice, analytics |
| [client-integration.md](client-integration.md) | How the current SPA calls the API, plus the bugs found while reading it |
| [gaps.md](gaps.md) | Feature-by-feature status: EXISTS, PARTIAL or MISSING |

### Endpoint files (`endpoints/`)

**Identity, account, user data**

| File | Route prefix | Area |
|---|---|---|
| [Auth.md](endpoints/Auth.md) | `/auth` | OAuth authorize, token, logout, isAuthenticated |
| [Profile.md](endpoints/Profile.md) | `/api/profile` | Display name |
| [Users.md](endpoints/Users.md) | `/Users` | Admin user list and exports; subscription and order cancellation |
| [Address.md](endpoints/Address.md) | `/Address` | Buyer invoice address |
| [Entitlements.md](endpoints/Entitlements.md) | `/Entitlements` | Owned one-time purchases |

**Catalog and playback**

| File | Route prefix | Area |
|---|---|---|
| [Blobs.md](endpoints/Blobs.md) | `/Blobs` | Catalog listing and metadata |
| [Collections.md](endpoints/Collections.md) | `/Collections` | Collections (bundles) |
| [Featured.md](endpoints/Featured.md) | `/Films` | Featured shelf |
| [FilmsAccess.md](endpoints/FilmsAccess.md) | `/Films` | Per-video access tier (admin) |
| [FilmsPromo.md](endpoints/FilmsPromo.md) | `/Films` | Promo flag (admin) |
| [Playback.md](endpoints/Playback.md) | `/Playback` | HLS URL mint |
| [Views.md](endpoints/Views.md) | `/Films` | View counts (`POST /Films/{id}/view`) |
| [Likes.md](endpoints/Likes.md) | `/Films` | Likes (`PUT`/`DELETE /Films/{id}/like`) |
| [Related.md](endpoints/Related.md) | `/Films` | Related videos / "up next" (`GET /Films/{id}/related?take=8`) |
| [Watchlist.md](endpoints/Watchlist.md) | `/me/watchlist` | The caller's saved videos (`PUT`/`DELETE /me/watchlist/{id}`, `GET /me/watchlist`) |
| [Progress.md](endpoints/Progress.md) | `/me/progress` | The caller's watch progress / continue watching (`PUT /me/progress/{id}`, `GET /me/progress?inProgress=true`) |
| [DeoVR.md](endpoints/DeoVR.md) | `/api/videos` | VR headset launch and descriptor |
| [Processing.md](endpoints/Processing.md) | `/Processing` | Upload and transcode (admin/creator) |

**Payments**

| File | Route prefix | Area |
|---|---|---|
| [ContentPrices.md](endpoints/ContentPrices.md) | `/ContentPrices` | One-time prices |
| [StripeCheckout.md](endpoints/StripeCheckout.md) | `/StripeCheckout` | Checkout sessions |
| [StripeProducts.md](endpoints/StripeProducts.md) | `/StripeProducts` | Subscription plan and prices |
| [StripeAccounts.md](endpoints/StripeAccounts.md) | `/StripeAccounts` | Stripe Connect onboarding |
| [Merchant.md](endpoints/Merchant.md) | `/Merchant` | Seller company data (admin) |
| [Mailbox.md](endpoints/Mailbox.md) | `/` on the mailbox host | Stripe webhook receiver (separate service) |

**Community**

| File | Route prefix | Area |
|---|---|---|
| [Comments.md](endpoints/Comments.md) | `/api/comments` | Comments, reports, comment settings |
| [AdminModeration.md](endpoints/AdminModeration.md) | `/api/admin/moderation` | OpenAI moderation key and status (admin) |
| [Announcements.md](endpoints/Announcements.md) | `/api/announcements` | News feed (reader) |
| [AdminAnnouncements.md](endpoints/AdminAnnouncements.md) | `/api/admin/announcements` | News CRUD (admin) |

**Site content and configuration**

| File | Route prefix | Area |
|---|---|---|
| [Pages.md](endpoints/Pages.md) | `/pages` | Public CMS pages |
| [AdminPages.md](endpoints/AdminPages.md) | `/admin/pages` | CMS authoring (admin) |
| [About.md](endpoints/About.md) | `/About` | Legacy About HTML |
| [AboutPromos.md](endpoints/AboutPromos.md) | `/About` | About-page promo carousel |
| [Regulations.md](endpoints/Regulations.md) | `/Regulations` | Terms of Service and Privacy Policy HTML |
| [Settings.md](endpoints/Settings.md) | `/Settings` | Instance settings (admin) and the public projection |
| [EntryNotice.md](endpoints/EntryNotice.md) | `/entry-notice` | Entry-notice HTML fragment |

**Operations**

| File | Route prefix | Area |
|---|---|---|
| [Error.md](endpoints/Error.md) | `/Error` | Stored client error logs (Admin-only) |
| [Version.md](endpoints/Version.md) | `/version` | Deploy verification |
| [Health.md](endpoints/Health.md) | `/health*` | Health checks |

Not documented as JSON endpoints:
- Login, registration and the account pages are SPA screens over the `/account` JSON API ([auth.md](auth.md), section 7). The former server-rendered `/Identity/Account/*` pages were removed in KAN-250 and answer 404, except three temporary redirects for links in old emails: `GET /Identity/Account/{ConfirmEmail,ResetPassword,ConfirmEmailChange}` → 302 to the matching SPA `/account/...` route (KAN-251; removed in KAN-254, 30 days after the production deploy).
- `/hangfire` is the admin job dashboard (`Program.cs:544-547`).

---

## Environments (hostnames only)

| Environment | Client (SPA) | API / IdP | Media (HLS) | Stripe webhooks | Source |
|---|---|---|---|---|---|
| Production | `myhub.com.pl` | `api.myhub.com.pl` | `media.myhub.com.pl` | `stripehooks.myhub.com.pl` | `deploy/.env.example:4-8`, `:57`; client `.env.production` |
| Per-prospect staging | `<name>.myhub.com.pl` | `api.<name>.myhub.com.pl` | `media.<name>.myhub.com.pl` | `hooks.<name>.myhub.com.pl` | `deploy/STAGING-CONVENTION.md` "Subdomain scheme" |
| Media Worker, dev | `dev.myhub.com.pl` (allowed origin) | n/a | Worker `dev` env | n/a | `workers/media-delivery/wrangler.toml:46` |
| Legacy test (Azure) | `myhubtestjs.azurewebsites.net` | `myhubtest.azurewebsites.net` | n/a | n/a | client `.env.myhubTest`. **[UNVERIFIED]** whether it still runs; `Program.cs:140` says the Azure origin was dropped. |
| Local | `localhost:44495` | `localhost:7034` | configured per developer | n/a | `appsettings.Development.json` (`ClientUrl`, `ApiUrl`); `Program.cs:152-156` |

The API is deployed **once per tenant**: each tenant has its own database, `CLIENT_ID` and hosts (`deploy/STAGING-CONVENTION.md` "Isolation model"). It is not multi-tenant within one process.

---

## Conventions

### JSON casing
- No global serializer options are set (`AddControllers()` at `Program.cs:500`). ASP.NET Core's System.Text.Json web defaults apply:
  - **camelCase** property names;
  - case-insensitive input binding.
- Exceptions:
  - `/auth/token` returns snake_case (`access_token`, `token_type`, `expires_in`), built as an anonymous object (`AuthController.cs:330-335`).
  - `GET /Users/GetAllUsersJson` returns PascalCase keys ([endpoints/Users.md](endpoints/Users.md)).
  - The production exception handler's ProblemDetails uses the RFC 7807 lower-case member names (`type`, `title`, `status`, `traceId`).

### Enums
- **Numbers by default.** There is no global `JsonStringEnumConverter`.
- **Strings** where the enum type or property carries a converter. Examples:
  - announcements (`DTOs/Announcements/*.cs`);
  - `AccessState` (`DTOs/Films/AccessState.cs`, request-only, rejects numbers);
  - the settings enums (KAN-43; see [public-config.md](public-config.md)).
- Each endpoint file states the wire format for every enum it uses.

### IDs
- Entity IDs are **Guid** strings: videos, collections, users, comments, entitlements, jobs, OAuth clients.
- JWT claims carry the user id and client id **upper-cased** (`Services/OAuth/JwtGenerator.cs:25-27`). Compare ids case-insensitively.

### Dates
- `DateTime` / `DateTimeOffset` properties serialize as **ISO-8601** (System.Text.Json default).
- Known exceptions are culture-formatted **strings**:
  - `FilmTileDto.createdOn` on `/Blobs/films` and `/Films/featured` (`DAL/Repositories/FilmsRepository.cs:77`, `FeaturedRepository.cs:41`);
  - `SubscriptionDates.dateRanges`.
  - Do not parse these as ISO.
- `GET /Users/GetAllUsersJson` writes every date as an ISO 8601 UTC string, independent of the server culture. The never-subscribed sentinel (`0001-01-01`) is not exported: `InvoicePeriodStartDateUTC` and `InvoicePeriodEndDateUTC` are `null` in the JSON and the cells are empty in `GetAllUsersExcel`.
- `VideoMetadata.Length` is free text, not a duration.

### Pagination
- **There is no shared envelope.** Offset paging appears only on:
  - `GET /Blobs/films`: `?pageNumber=1&pageSize=24` → `{ films[], currentPage, totalPages, hasMore }`, with no total item count ([endpoints/Blobs.md](endpoints/Blobs.md));
  - `GET /Blobs/marketingFilms` (admin);
  - the admin user list on `/Users` (whose `hasMore` and `totalPages` are buggy; see [endpoints/Users.md](endpoints/Users.md)).
- These lists are **unpaged**: collections, featured, comments, announcements, entitlements.

### Errors
- **Every controller carries `[ApiController]`.** So:
  - model-binding and validation failures → **400 `application/problem+json`** (ValidationProblemDetails);
  - bare `NotFound()` / `Unauthorized()` / `StatusCode(4xx)` → ProblemDetails bodies.
- Many actions also return **custom shapes**, documented per endpoint:
  - plain strings, e.g. `BadRequest("...")`, `NotFound("Video is not available ...")`;
  - OAuth `{"error":"invalid_request"}`;
  - ad-hoc objects such as `{isAuthenticated:false}`.
- `<Nullable>enable</Nullable>` (csproj:8) makes non-nullable string and DTO properties **implicitly required**. Several hand-written 400 messages are unreachable because of this (see the endpoint files).
- JwtBearer challenges: 401 with `WWW-Authenticate: Bearer` and an empty body; 403 with an empty body.
- Identity-cookie endpoints: raw 401/403 for API callers; a 302 to the login page when `Accept` contains `text/html` (`Program.cs:482-496`, `:592-593`).
- Unhandled exceptions:
  - **Every environment except Development** (KAN-149, `Composition/ExceptionHandlingExtensions.cs`, wired by `UseMyHubExceptionHandling` in `Program.cs`): **500 `application/problem+json`** carrying only a generic title and the trace id — no message, stack, exception type or inner exception:
    ```json
    { "type": "https://tools.ietf.org/html/rfc9110#section-15.6.1", "title": "An unexpected error occurred.", "status": 500, "traceId": "00-…-…-01" }
    ```
    The full exception is logged server-side by the exception-handler middleware; quote the `traceId` to find it.
  - **Development:** the developer exception page (unchanged).
  - Actions that catch exceptions themselves follow the same rule: generic message + trace id in the body, exception in the log (e.g. [StripeCheckout](endpoints/StripeCheckout.md)).

### CORS and credentials

| | |
|---|---|
| Production policy | Origins from config `ClientUrl` (env `CLIENT_URL`), split on `,`/`;`, normalized to `scheme://host[:port]` (`Auth/AccountApi/SpaOrigins.cs`). **`AllowCredentials`**. Request headers limited to `Content-Type`, `X-CSRF`, `Accept-Language` (plus the CORS-safelisted ones such as `Accept`); methods `GET`, `POST`, `PUT`, `PATCH`, `DELETE`; preflight cached 10 min (`Auth/AccountApi/AccountApiExtensions.cs`, KAN-229). In Production the app refuses to start when `ClientUrl` is empty or has a non-https entry. |
| Development policy | Origin `https://localhost:44495` only, same header/method allowlist. |
| Credentials | Auth is cookie-based (`stac`/`ltrt`, SameSite=Lax, host-only on the API host). Cross-origin calls need `credentials: 'include'`. `Authorization: Bearer` is also accepted by JwtBearer endpoints ([auth.md §2.3](auth.md#23-how-the-api-accepts-the-access-token)), but `Authorization` is not in the CORS header allowlist, so a cross-origin browser client cannot send it until it is added. |
| Media host | Separate CORS: a single `ALLOWED_ORIGIN` on the Worker ([playback.md §3.1](playback.md#31-the-media-delivery-worker-workersmedia-deliverysrcindexts)). |
| CSRF | Every write (`POST`, `PUT`, `PATCH`, `DELETE`) that can be authorized by a cookie carries `[RequireSpaOrigin]`: `Origin` must equal a `ClientUrl` origin and `X-CSRF: 1` must be sent, otherwise **403 `csrf_failed`**. A signed-out caller gets 401 first. `POST /auth/token` checks only `Origin`. Not covered, because no cookie authorizes them: `POST /Films/{id}/view`, `POST /pages/{slug}/inquiries`. `Tests/CsrfCoverageTests.cs` fails for a new write without the attribute. |
| `[RestrictOrigin]` | Removed (KAN-192). It was never applied to any endpoint. Use `[RequireSpaOrigin]` (above). Earlier per-endpoint notes saying "`[RestrictOrigin]` not used" are still accurate. |

### Localization
- UI culture `en-US` (default) or `pl-PL`: the `.AspNetCore.Culture` cookie first, then `Accept-Language` by primary subtag, so `pl` is enough (`Program.cs`, `Utils/AcceptLanguageUiCultureProvider.cs`). The SPA writes the cookie on its own host only, so calls to the API host rely on the header. The header changes the UI culture only, never number or date formatting.
- Localized content fields (announcements, entry notice) are maps keyed by language code. See [public-config.md](public-config.md).

### Caching
- The output cache applies only to the `MarketingPage` policy: SSR `/pages/{slug}`, 5 min, varying by slug and entry-notice state (`Program.cs:513-524`).
- `/auth/authorize` and `/auth/token` send `Cache-Control: no-store` (`AuthController.cs:167`, `:206`).
- Everything else: none set in code unless the endpoint file says otherwise.
- The server-side settings cache (`IMemoryCache`) is described in [public-config.md](public-config.md).

---

## OpenAPI

**Not exported. No `openapi.json` is included.**
- Swashbuckle is referenced (`Swashbuckle.AspNetCore` 6.4.0 in the csproj) and registered (`AddSwaggerGen`, `Program.cs:508`).
- The UI and JSON are served **only in Development** (`Program.cs:551-554`), at `/swagger` and `/swagger/v1/swagger.json`.
- It could not be produced for this commit: the machine used to write these docs has **no .NET SDK installed** (`dotnet --list-sdks` returns none), so neither a local Development run nor the Swashbuckle CLI was possible.

To generate it locally, follow the existing procedure in [docs/guides/rest.md](../guides/rest.md) (lines 20-29):
1. Run the API in Development. It needs Postgres plus the Development config keys, because `Program.cs` fails fast without them.
2. Fetch `/swagger/v1/swagger.json` into `docs/rest/openapi.json` (git-ignored).
3. Render it with Redoc.

Note: `docs/api/` is also the output directory of `dotnet docfx metadata` (`docs/docfx.json`, `"dest": "api"`) and is listed in `.gitignore:384`. The Markdown files here are committed explicitly; generated DocFX YAML written next to them stays untracked.

The generated document carries no auth-scheme or response-shape annotations (plain `AddSwaggerGen()`), so these Markdown files stay the more complete reference.

---
