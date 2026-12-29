# Error (stored client error logs, Admin-only)

- **Controller:** `ErrorController` — `MyHub.VideoHosting.API/Controllers/ErrorController.cs`
- **Route prefix:** `/Error` (`[Route("[controller]")]`, `ErrorController.cs:22`)
- **Class-level attributes:** `[ApiController]` (`:23`) and `[Authorize(AuthenticationSchemes = JwtBearer, Policy = RoleNames.AdminPolicy)]` (`:24`). Both actions require a bearer token whose user has the `Admin` role (`Program.cs:506-507`). This applies since KAN-150. Before that, both actions were anonymous.

Free-text error logs, stored in the `ClientErrors` table (`MyHub.VideoHosting.DAL/Repositories/ErrorLogsRepository.cs:25-36`).

**This is not the exception-handler route.** The production exception handler is `UseMyHubExceptionHandling` (`Composition/ExceptionHandlingExtensions.cs`, KAN-149: ProblemDetails with a generic title + `traceId` only). It never re-executes to `/Error`, so the auth on this controller has no effect on 500 responses.

**No client calls this controller.** Neither the React SPA (`CreativeCookies.VideoHosting.ClientApp/src`) nor the API itself references `/Error`. That is why there is no anonymous or rate-limited write path. If a client-side error sink is needed later, add it as a separate endpoint, authenticated or rate-limited and with a size cap.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/Error` | Admin (JwtBearer) | List stored error logs |
| POST | `/Error` | Admin (JwtBearer) | Store an error log |

Common auth responses for both actions:
- `401` — no or invalid bearer token. Nothing is read or written.
- `403` — authenticated but not Admin. Nothing is read or written.

---

### `GET /Error`
- **Source:** `MyHub.VideoHosting.API/Controllers/ErrorController.cs:35`
- **Auth:** Admin.
- **Params / Body:** none.
- **Response:** `200 OK`, a JSON array of `ErrorLogDto`, `[{"log": "..."}, ...]`. No paging or ordering: every stored row is returned.
  - KAN-150 fixed two bugs that broke this action. It was missing an `await`, so MVC serialized a `Task` instead of the list. The repository also used `Cast<ErrorLogDto>()` over `ClientException` entities, which threw `InvalidCastException` on the first row. It now projects instead (`ErrorLogsRepository.cs:17-23`).
- **Status codes:** `200`, `401`, `403`, `500` (DB failure).
- **Caching:** None set in code.
- **Example:**
  ```http
  GET /Error HTTP/1.1
  Host: api.example.com
  Authorization: Bearer <admin access token>
  ```
  ```json
  [ { "log": "TypeError: x is undefined at Player.js:42" } ]
  ```
- **Notes:** stored logs can contain request data, which is why this is Admin-only.

---

### `POST /Error`
- **Source:** `MyHub.VideoHosting.API/Controllers/ErrorController.cs:43`
- **Auth:** Admin.
- **Consumes:** `application/json` only (`[Consumes("application/json")]`, `:42`). Any other `Content-Type` gets `415 Unsupported Media Type`.
- **Body:** `ErrorLogDto` (`MyHub.VideoHosting.DTOs/ErrorLogDto.cs:9`)

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `log` | string | yes | Free text. Non-nullable `string` in a `<Nullable>enable</Nullable>` project, so with `[ApiController]` it is implicitly `[Required]`: a missing, null, empty or whitespace-only value gets a 400 ValidationProblemDetails before the action runs. That makes the action's own `BadRequest("ErrorLog cannot be null or empty.")` (`ErrorController.cs:46-49`) effectively unreachable. There is no maximum length in code. |

- **Response:** `201 Created`, with body `ErrorLogDto` echoing the stored text, `{"log": "..."}` (`ErrorController.cs:55`). `CreatedObjectResult` sets the status to 201 (`MyHub.VideoHosting.API/Utils/CreatedObjectResult.cs:12-14`). There is **no `Location` header**, and no id is returned.
- **Status codes:**
  - `201` — stored.
  - `400` — ValidationProblemDetails (missing or blank `log`, or malformed JSON).
  - `401` / `403` — not authenticated / not Admin.
  - `415` — wrong content type.
  - `429` — rate limit (KAN-182, policy `ErrorLog`, per client IP; checked before authentication). `Retry-After` header + `application/problem+json`. Defaults/config keys: `deploy/RUNBOOK.md`, "Rate limiting".
  - `500` — DB failure. The action can also throw `InvalidOperationException("IErrorLogsRepository returned null with valid input")` (`ErrorController.cs:59`), but the repository never returns null after `AddAsync`.
- **Caching:** None set in code.
- **Example:**
  ```http
  POST /Error HTTP/1.1
  Host: api.example.com
  Authorization: Bearer <admin access token>
  Content-Type: application/json

  { "log": "TypeError: x is undefined at Player.js:42" }
  ```
  ```json
  { "log": "TypeError: x is undefined at Player.js:42" }
  ```
