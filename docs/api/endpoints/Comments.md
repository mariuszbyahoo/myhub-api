# Comments

- **Controller:** `CommentsController` (`MyHub.VideoHosting.API/Controllers/CommentsController.cs:25`)
- **Route prefix:** `api/comments` (`CommentsController.cs:23`) — note the `api/` prefix, unlike most `[controller]`-routed controllers in this API.
- **Class-level attributes:** `[ApiController]` (`:22`), `[Route("api/comments")]` (`:23`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (`:24`).
- **[RestrictOrigin]:** not used on this controller.

## Summary

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/api/comments?videoId={guid}` | anonymous (optionally identifies caller via JwtBearer) | List all comments of a video (newest first, no paging) |
| GET | `/api/comments/settings` | anonymous | Read the GLOBAL comments on/off flag |
| PUT | `/api/comments/settings` | Admin policy (JwtBearer) | Set the GLOBAL comments flag |
| PUT | `/api/comments/video/{videoId}/enabled` | Admin policy (JwtBearer) | Set the PER-VIDEO comments flag |
| POST | `/api/comments` | authenticated (JwtBearer) | Post a comment (switch → access gate → moderation → write) |
| POST | `/api/comments/{id}/report` | authenticated (JwtBearer) | Report a comment (idempotent per reporter) |
| GET | `/api/comments/reports` | Admin policy (JwtBearer) | Admin moderation queue (comments with open reports) |
| POST | `/api/comments/reports/{commentId}/dismiss` | Admin policy (JwtBearer) | Dismiss all open reports on a comment |
| DELETE | `/api/comments/{id}` | authenticated (JwtBearer) | Hard-delete own comment (admins: any comment) |

## Authentication: what credential Comments requires

**Scheme.** Every non-anonymous action on this controller uses the **JwtBearer** scheme (`CommentsController.cs:24`, and again on the admin actions at `:102`, `:114`, `:205`, `:211`). It does **not** use the Identity application cookie. This is the same JwtBearer scheme used by most other admin/catalog endpoints — Comments is not on a different scheme. (Program.cs:426-438 documents that some *other* SPA endpoints use the Identity cookie instead; Comments is not one of them.)

**Where the token is read from.** JwtBearer's `OnMessageReceived` replaces the token with the value of the `stac` cookie whenever that cookie is present (`MyHub.VideoHosting.API/Program.cs:462-470`). If no `stac` cookie is sent, the handler falls back to its standard behaviour of reading `Authorization: Bearer <jwt>` (framework default; not overridden in code). If both are sent, the cookie wins.

**Validation.** Issuer must equal config `ApiUrl`, audience must match config client id case-insensitively, lifetime and signature are validated (`Program.cs:447-459`).

**Claims the controller reads.** `ClaimTypes.NameIdentifier` (user id, lower-cased by the controller, e.g. `CommentsController.cs:135`) and `ClaimTypes.Role` (`:228`, and the Admin policy). The token is minted with exactly these claims plus `client_id` and `ClaimTypes.Email` (`MyHub.VideoHosting.Services/OAuth/JwtGenerator.cs:23-29`). The Admin policy is `RequireRole("admin")` (`Program.cs:505-506`; `RoleNames.Admin = "admin"`, `MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:12`); admins are minted with the single role `admin` (`MyHub.VideoHosting.API/Controllers/AuthController.cs:311-312`, `:357-358`).

**How the credential is established.** `stac` is set by `POST /auth/token` (OAuth authorization-code + PKCE grant) at `AuthController.cs:325`, and re-issued by the refresh-token grant of the same endpoint at `AuthController.cs:369`. The refresh grant reads the refresh token only from the `ltrt` cookie (`AuthController.cs:348`) and rotates both cookies (`:369-372`). Cookie options: `HttpOnly`, `Secure`, `SameSite=None`, `Expires` = now + 1 h for `stac`, now + 8 h for `ltrt` (`AuthController.cs:578-587`, called with `1` at `:324/:368` and `8` at `:327/:371`). The JWT itself also expires after 1 h (`JwtGenerator.cs:30`); the refresh token after 8 h (`JwtGenerator.cs:56`).

**Consequences for a client (relevant to the reported "comments + refresh token" issue):**
1. After ~1 h the browser drops the `stac` cookie (its `Expires` passes). From then on, `POST/DELETE /api/comments...` reach JwtBearer with no token and the authorization middleware answers **401** (empty body, `WWW-Authenticate: Bearer`). The client must call the refresh grant (`POST /auth/token`, `grant_type=refresh_token`, form field `client_id`, with the `ltrt` cookie) and retry. There is no comments-specific refresh path.
2. `GET /api/comments` **never returns 401**: it is `[AllowAnonymous]` and authenticates JwtBearer opportunistically (`CommentsController.cs:66-69`). An expired/missing `stac` silently degrades to anonymous, so every comment comes back with `isMine: false`. A client that only refreshes on 401 will therefore not notice the expiry on the list call — the first sign is a 401 on POST/DELETE/report.
3. Being "logged in" according to the Identity application cookie (established by `/auth/isAuthenticated`, `Program.cs:431-434`) is **not** sufficient for Comments: an Identity cookie without a valid `stac` still gets 401 here.
4. Cross-origin clients must send credentials (`fetch(..., { credentials: 'include' })`) so the `stac` cookie is attached (it is `SameSite=Lax`, so the client must be on the same site as the API), and their origin must be listed in config `ClientUrl` (comma/semicolon-separated), which feeds the Production CORS policy with `AllowCredentials()` (`Program.cs:141-150`). Alternatively send `Authorization: Bearer <access_token>` using the `access_token` value returned in the `/auth/token` JSON body (`AuthController.cs:330-335`) and make sure no stale `stac` cookie is sent alongside it.

**`Forbid()` inside actions.** `Add` (`:150`) and `Delete` (`:230`) return `Forbid()` with no scheme. That goes to the default forbid scheme, which falls back to the default challenge scheme = Identity application cookie (`Program.cs:443`). Its `OnRedirectToAccessDenied` returns a bare **403** for non-HTML requests and a **302 redirect** to the SPA when the request's `Accept` contains `text/html` (`Program.cs:490-495`, `WantsHtml` at `:622-624`). API clients should send `Accept: application/json`.

## Common error shapes

- `[ApiController]` is present, so model-binding/validation failures return **400** `application/problem+json` (`ValidationProblemDetails`) automatically. The API project has `<Nullable>enable</Nullable>` (`MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj:8`), so non-nullable reference-type properties and non-nullable `[FromBody]` parameters are implicitly required (ASP.NET Core default behaviour; no override found in code).
- `BadRequest("text")`, `NotFound("text")`: string body — `text/plain` for `Accept: */*`, a JSON string literal for `Accept: application/json` (framework content negotiation).
- `Unauthorized()`, `StatusCode(500)` with no body: converted to `ProblemDetails` by `[ApiController]` client-error mapping.
- Auth middleware 401/403 on JwtBearer-gated actions: empty body.
- Production unhandled exceptions: 500 ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`).

## Caching

None set in code for any action on this controller.

---

### `GET /api/comments`
- **Source:** `MyHub.VideoHosting.API/Controllers/CommentsController.cs:57`
- **Auth:** anonymous (`[AllowAnonymous]`, `:56`). Optionally identifies the caller: explicitly runs `AuthenticateAsync(JwtBearer)` (`:67`); on success uses its `NameIdentifier` (lower-cased) to compute `isMine` (`:68-69`). Missing/expired token = anonymous, not an error (`:61-65`).
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| `videoId` | Guid | yes | Missing → binds `Guid.Empty` → 400 `"videoId is required"` (`:59`). Malformed GUID → 400 ProblemDetails (model binding). |

- **Paging / sorting / filtering:** none. Returns **all** non-deleted comments for the video in a single list, ordered by `CreatedAt` descending (`MyHub.VideoHosting.DAL/Repositories/CommentRepository.cs:34-42`). No `skip`/`take`/cursor exists.
- **Access gating:** none. Comments are public even on gated videos (`CommentsController.cs:50-53`). The comments on/off switches are **not** consulted on read: existing comments are still listed when commenting is disabled.
- **Response:** `200` — JSON array of `CommentDto` (`MyHub.VideoHosting.DTOs/Comments/CommentDto.cs:21-27`).

| field | type | nullable | notes |
|---|---|---|---|
| `id` | string (GUID) | no | Comment id |
| `author` | string | no | Display label: the user's `DisplayName` if set, else the local part of the Identity `UserName` (email) before `@`; `"User"` if empty or begins with `@` (`CommentDto.cs:39-51`). Never an email or user id. |
| `videoMetadataId` | string (GUID) | no | Video id |
| `content` | string | no | Comment text as stored (original language; moderation's translation is not stored) |
| `createdAt` | string (ISO 8601 `DateTimeOffset`) | no | UTC at insert (`CommentRepository.cs:64`) |
| `isMine` | boolean | no | `true` when the authenticated caller's user id equals the comment's stored `UserId` (case-insensitive, `CommentRepository.cs:52-53`). UI hint only; DELETE re-checks ownership server-side. |

- **Status codes:**
  - 200 — list (possibly empty). A non-existent `videoId` also yields `200 []` (no existence check).
  - 400 — `"videoId is required"` (string) when `videoId` is empty GUID; ProblemDetails when malformed.
  - 500 — unhandled exception.
- **Caching:** None set in code.
- **Example:**
```http
GET /api/comments?videoId=3f2b8c1e-0d5a-4c7e-9a51-2b7e6d1c9f00 HTTP/1.1
Host: api.example.com
Accept: application/json
Cookie: stac=<jwt>
```
```json
[
  {
    "id": "a1c4e0f2-6b7d-4f1e-8c2a-1d3e5f7a9b0c",
    "author": "jane",
    "videoMetadataId": "3f2b8c1e-0d5a-4c7e-9a51-2b7e6d1c9f00",
    "content": "Great scene!",
    "createdAt": "2026-10-20T18:42:11.512+00:00",
    "isMine": true
  }
]
```

### `GET /api/comments/settings`
- **Source:** `CommentsController.cs:96`
- **Auth:** anonymous (`[AllowAnonymous]`, `:95`).
- **Params / Body:** none.
- **Response:** `200` — `CommentsSettingsResponse` (nested class, `CommentsController.cs:80-83`).

| field | type | nullable | notes |
|---|---|---|---|
| `commentsEnabled` | boolean | no | GLOBAL flag from `MyHubSettings.CommentsEnabled` (default `true`, `MyHub.VideoHosting.DTOs/Settings/MyHubSettingsModel.cs:23`). Effective commenting on a video = global AND that video's own flag (`CommentsController.cs:76-78`, enforced at `:144`). |

- **Status codes:** 200; 500 on unhandled exception.
- **Caching:** None set in code.
- **Notes:** The per-video half of the switch is not exposed here; it is part of the video metadata (`VideoMetadataDto.CommentsEnabled`, `MyHub.VideoHosting.DTOs/Films/VideoMetadataDto.cs:55`), documented with the films/blobs endpoints.
- **Example:**
```http
GET /api/comments/settings HTTP/1.1
Host: api.example.com
```
```json
{ "commentsEnabled": true }
```

### `PUT /api/comments/settings`
- **Source:** `CommentsController.cs:103`
- **Auth:** Admin policy (`RoleNames.AdminPolicy` = `"Admin"` → `RequireRole("admin")`), JwtBearer scheme (`:102`).
- **Body:** `SetCommentsEnabledRequest` (`CommentsController.cs:85-88`)

| name | type | required | notes |
|---|---|---|---|
| `enabled` | boolean | no (defaults `false` if omitted) | New GLOBAL value |

- **Response:** `200` — `CommentsSettingsResponse` (`:80-83`) with the value re-read after saving (`:109`).
- **Status codes:**
  - 200 — saved.
  - 400 — ProblemDetails when the body is empty/unparseable (the parameter is non-nullable, so the explicit `"A body is required"` branch at `:105` is effectively unreachable).
  - 401 — no/invalid JwtBearer token (empty body).
  - 403 — authenticated but not `admin` (empty body).
  - 500 — unhandled exception.
- **Caching:** None set in code.
- **Notes:** Read-modify-write of the whole settings model so other settings are preserved (`:99-100`, `:106-108`).
- **Example:**
```http
PUT /api/comments/settings HTTP/1.1
Host: api.example.com
Content-Type: application/json
Cookie: stac=<admin-jwt>

{ "enabled": false }
```
```json
{ "commentsEnabled": false }
```

### `PUT /api/comments/video/{videoId}/enabled`
- **Source:** `CommentsController.cs:115`
- **Auth:** Admin policy, JwtBearer (`:114`).
- **Route params:**

| name | type | required | notes |
|---|---|---|---|
| `videoId` | Guid (`{videoId:guid}` constraint) | yes | Non-GUID → route does not match → 404 |

- **Body:** `SetCommentsEnabledRequest` (`:85-88`) — `enabled` boolean.
- **Response:** `200` — `CommentsSettingsResponse` echoing `body.Enabled` (`:120`).
- **Status codes:**
  - 200 — saved (`FilmsRepository.SetCommentsEnabled`, `MyHub.VideoHosting.DAL/Repositories/FilmsRepository.cs:145-152`).
  - 400 — ProblemDetails for empty/invalid body.
  - 401 / 403 — as above.
  - 404 — `"Video not found"` (string) when the video does not exist (`:119`).
  - 500 — unhandled exception.
- **Caching:** None set in code.
- **Example:**
```http
PUT /api/comments/video/3f2b8c1e-0d5a-4c7e-9a51-2b7e6d1c9f00/enabled HTTP/1.1
Host: api.example.com
Content-Type: application/json
Cookie: stac=<admin-jwt>

{ "enabled": false }
```
```json
{ "commentsEnabled": false }
```

### `POST /api/comments`
- **Source:** `CommentsController.cs:130`
- **Auth:** authenticated, JwtBearer (class-level `:24`). Any role.
- **Body:** `AddCommentRequest` (`CommentsController.cs:123-127`)

| name | type | required | notes |
|---|---|---|---|
| `videoId` | Guid | yes | `Guid.Empty`/missing → 400 `"videoId and content are required"` (`:132-133`) |
| `content` | string | yes | Non-nullable → implicitly `[Required]`: missing/empty/whitespace → 400 ProblemDetails from model validation (before the action's own string check). No maximum length in code or EF model (`MyHub.VideoHosting.DAL/DAOs/Comment.cs:16`, `MyHub.VideoHosting.DAL/Contexts/AppDbContext.cs:110-125`). |

- **Processing order:**
  1. User id from `NameIdentifier` (lower-cased) — missing → 401 (`:135-136`).
  2. Video lookup — missing → 404 (`:138-139`).
  3. Comments switch: global `CommentsEnabled` AND video `CommentsEnabled` — off → **409** `{ "error": "Comments are disabled for this video." }` (`:144-145`).
  4. Access gate `IContentAccessResolver.CanAccessVideoAsync(userId, videoId, isPublic, includedInSubscription, freeForRegistered)` (`:149-150`): allowed if the video is public, is an /about promo, is free-for-registered, the caller is admin, the video is included in subscription and the caller has an active subscription window, or the caller holds a per-video/per-collection entitlement (`MyHub.VideoHosting.Services/ContentAccessResolver.cs:30-54`). Denied → `Forbid()` → 403 (see "Forbid() inside actions").
  5. Moderation (`IContentModerationService.CheckAsync`, `:155`): content is translated to English, then sent to OpenAI moderation. Blocks only on categories `sexual/minors`, `hate`, `hate/threatening`, `harassment/threatening`, `violence/graphic`, `illicit`, `illicit/violent`, `self-harm/instructions` (`MyHub.VideoHosting.Services/ContentModeration/OpenAIModerationService.cs:37-47`), or on a translation refusal. Both OpenAI calls (translation + moderation) have a per-attempt timeout (config `OpenAI:RequestTimeoutSeconds`, default 10 s) and up to `OpenAI:MaxRetries` (default 2) retries with exponential backoff + jitter (`OpenAI:RetryBaseDelayMilliseconds`, default 500 ms) on timeout, transport error, 5xx and 429; `Retry-After` is honoured, every delay capped at 5 s (`MyHub.VideoHosting.Services/OpenAI/OpenAIRetryingSender.cs`). Everything else — no API key, any HTTP error after retries **including 429**, malformed response, exceptions — **fails open** (comment allowed). A provider failure after retries additionally logs a Warning with the new comment's id (never its text) in `CommentsController.Add` (KAN-204).
  6. Insert (`CommentRepository.cs:57-83`).
- **Response:** `201 Created` — `CommentDto` (`CommentDto.cs:21-27`, fields as in GET; `isMine` is always `true`). `Location` header points at `GET /api/comments?videoId={videoId}` (`CreatedAtAction(nameof(GetByVideo), ...)`, `:167`).
- **Status codes:**
  - 201 — created.
  - 400 — `"videoId and content are required"` (string) or ProblemDetails (validation / empty body).
  - 401 — no/invalid/expired token (empty body, from auth middleware); or ProblemDetails from `Unauthorized()` at `:136` if the token lacks `NameIdentifier`.
  - 403 — access gate denied (`Forbid()`; bare 403, or 302 redirect if `Accept` includes `text/html`).
  - 404 — `"Video not found"` (string).
  - 409 — `{ "error": "Comments are disabled for this video." }`.
  - 422 — `{ "error": "<message>" }` where message is `"Your comment cannot be posted for the following reasons:\n• ..."` with one bullet per flagged category (`OpenAIModerationService.cs:237-256`, returned at `CommentsController.cs:160-163`). Since KAN-204 an OpenAI 429 no longer produces 422 (it fails open after retries); the legacy `rate_limit` message mapping is unused.
  - 500 — unhandled exception.
- **Caching:** None set in code.
- **Example:**
```http
POST /api/comments HTTP/1.1
Host: api.example.com
Content-Type: application/json
Accept: application/json
Cookie: stac=<jwt>

{ "videoId": "3f2b8c1e-0d5a-4c7e-9a51-2b7e6d1c9f00", "content": "Loved the lighting." }
```
```http
HTTP/1.1 201 Created
Location: https://api.example.com/api/comments?videoId=3f2b8c1e-0d5a-4c7e-9a51-2b7e6d1c9f00
Content-Type: application/json; charset=utf-8
```
```json
{
  "id": "b6f0d7a2-93c1-4b6e-a4f5-0c2d8e1f3a47",
  "author": "jane",
  "videoMetadataId": "3f2b8c1e-0d5a-4c7e-9a51-2b7e6d1c9f00",
  "content": "Loved the lighting.",
  "createdAt": "2026-10-23T09:15:02.118+00:00",
  "isMine": true
}
```
- **Notes:** No replies/threads (no parent id on `Comment`, `Comment.cs:11-19`), no edit endpoint, no likes, no per-user rate limit on posting in code.

### `POST /api/comments/{id}/report`
- **Source:** `CommentsController.cs:184`
- **Auth:** authenticated, JwtBearer (class-level).
- **Route params:** `id` — Guid (`{id:guid}`), comment id.
- **Body:** `ReportCommentRequest?` (`CommentsController.cs:172-175`) — optional; an empty body is accepted (nullable parameter).

| name | type | required | notes |
|---|---|---|---|
| `reason` | string | no | Truncated to 500 chars (`:177`, `:189-191`) |

- **Response / Status codes:**
  - 201 — `{ "reported": true }` — first report by this user (`:196`).
  - 200 — `{ "reported": true, "alreadyReported": true }` — this user already reported this comment, including a lost concurrent race (`:197`; `CommentRepository.cs:107-108`, `:123-128`).
  - 404 — `"Comment not found"` (string) when the comment does not exist (`:198`; `CommentRepository.cs:102-103`).
  - 401 — no/invalid token (empty body) or ProblemDetails from `Unauthorized()` (`:187`).
  - 500 — ProblemDetails for an unknown outcome (`:199`), or unhandled exception.
- **Caching:** None set in code.
- **Notes:** A user may report their own comment (no check).
- **Example:**
```http
POST /api/comments/b6f0d7a2-93c1-4b6e-a4f5-0c2d8e1f3a47/report HTTP/1.1
Host: api.example.com
Content-Type: application/json
Cookie: stac=<jwt>

{ "reason": "Spam link" }
```
```json
{ "reported": true }
```

### `GET /api/comments/reports`
- **Source:** `CommentsController.cs:206`
- **Auth:** Admin policy, JwtBearer (`:205`).
- **Params / Body:** none. No paging.
- **Response:** `200` — JSON array of `ReportedCommentDto` (`MyHub.VideoHosting.DTOs/Comments/ReportedCommentDto.cs:10-18`), ordered by `reportCount` desc then `latestReportedAt` desc (`CommentRepository.cs:182-183`). Only reports with `DismissedAt == null` count (`:137`).

| field | type | nullable | notes |
|---|---|---|---|
| `commentId` | string (GUID) | no | |
| `videoMetadataId` | string (GUID) | no | |
| `author` | string | no | Same non-PII label rule as `CommentDto.author` (`CommentRepository.cs:176`) |
| `content` | string | no | |
| `createdAt` | string (ISO 8601) | no | Comment creation time |
| `reportCount` | integer | no | Number of open reports (one per distinct reporter) |
| `latestReason` | string | yes | Reason of the most recent open report |
| `latestReportedAt` | string (ISO 8601) | no | |

- **Status codes:** 200; 401; 403; 500.
- **Caching:** None set in code.
- **Example:**
```json
[
  {
    "commentId": "b6f0d7a2-93c1-4b6e-a4f5-0c2d8e1f3a47",
    "videoMetadataId": "3f2b8c1e-0d5a-4c7e-9a51-2b7e6d1c9f00",
    "author": "jane",
    "content": "Loved the lighting.",
    "createdAt": "2026-10-23T09:15:02.118+00:00",
    "reportCount": 2,
    "latestReason": "Spam link",
    "latestReportedAt": "2026-10-23T10:01:44.903+00:00"
  }
]
```

### `POST /api/comments/reports/{commentId}/dismiss`
- **Source:** `CommentsController.cs:212`
- **Auth:** Admin policy, JwtBearer (`:211`).
- **Route params:** `commentId` — Guid (`{commentId:guid}`).
- **Body:** none.
- **Response / Status codes:**
  - 204 — all open reports on the comment marked dismissed (`DismissedAt`, `DismissedByUserId` set; rows kept) (`CommentRepository.cs:187-204`).
  - 404 — `"No open reports for that comment"` (string) (`:218`).
  - 401 — no/invalid token (empty) or ProblemDetails from `Unauthorized()` (`:215`); 403 non-admin; 500.
- **Caching:** None set in code.
- **Notes:** A dismissed reporter cannot re-report the same comment: the existing row still matches the idempotency check (`CommentRepository.cs:107`), so it returns 200 `alreadyReported` and the comment does not re-enter the queue for that reporter.
- **Example:**
```http
POST /api/comments/reports/b6f0d7a2-93c1-4b6e-a4f5-0c2d8e1f3a47/dismiss HTTP/1.1
Host: api.example.com
Cookie: stac=<admin-jwt>
```
`HTTP/1.1 204 No Content`

### `DELETE /api/comments/{id}`
- **Source:** `CommentsController.cs:223`
- **Auth:** authenticated, JwtBearer (class-level). Admin detection via `User.IsInRole("admin") || User.IsInRole("ADMIN")` (`:228`).
- **Route params:** `id` — Guid (`{id:guid}`).
- **Semantics:** **hard delete** (`CommentRepository.cs:92-94`). Owner (stored `UserId` equals caller, case-insensitive) or admin only (`:89-90`). The `IsDeleted` column exists but is not used by this path (`Comment.cs:8-9`).
- **Status codes:**
  - 204 — deleted.
  - 403 — not the owner and not admin, **or the comment does not exist** (repository returns `false` for both, `CommentRepository.cs:88-90`; controller maps `false` to `Forbid()`, `CommentsController.cs:230`). Bare 403, or 302 redirect if `Accept` includes `text/html`.
  - 401 — no/invalid token (empty) or ProblemDetails from `Unauthorized()` (`:226`).
  - 500 — unhandled exception.
- **Caching:** None set in code.
- **Example:**
```http
DELETE /api/comments/b6f0d7a2-93c1-4b6e-a4f5-0c2d8e1f3a47 HTTP/1.1
Host: api.example.com
Accept: application/json
Cookie: stac=<jwt>
```
`HTTP/1.1 204 No Content`

## Quirks

- Deleting a non-existent comment returns 403, not 404 (`CommentRepository.cs:88`, `CommentsController.cs:230`).
- `Forbid()` is routed through the Identity cookie handler, so a browser-style `Accept: text/html` request gets a redirect instead of 403 (`Program.cs:490-495`).
- `GET /api/comments` hides token expiry (degrades to anonymous; `isMine` all `false`), see "Consequences for a client".
- Moderation fails open on every provider error after bounded retries, 429 included (KAN-204). Worst case, a comment POST can wait for two OpenAI calls × 3 attempts × 10 s plus backoff before failing open.
- No paging on either the comment list or the admin queue.
