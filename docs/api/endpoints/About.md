# About (legacy About-page HTML)

- **Controller:** `AboutController` — `MyHub.VideoHosting.API/Controllers/AboutController.cs`
- **Route prefix:** `/About` (`[Route("[controller]")]`, `AboutController.cs:10`). ASP.NET routing is case-insensitive, so `/about` also matches.
- **Class-level attributes:** `[ApiController]` (`AboutController.cs:11`). No class-level `[Authorize]`; there is no global fallback policy in `Program.cs` (`Program.cs:505-506` only adds the named `Admin` policy), so actions without `[Authorize]` are anonymous.
- The `/About/promos*` routes share this URL prefix but live in a different controller — see [AboutPromos.md](AboutPromos.md).

This is the **legacy** About page: a single HTML blob stored in the `AboutPageContent` table. The newer Section Engine also seeds an engine page with slug `about` (see [Pages.md](Pages.md)); the two are independent stores.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/About` | anonymous | Read the stored About-page HTML blob |
| PUT | `/About` | role `admin`/`ADMIN`/`Admin` (Identity cookie) | Replace the About-page HTML blob |

---

### `GET /About`
- **Source:** `MyHub.VideoHosting.API/Controllers/AboutController.cs:22`
- **Auth:** anonymous (no `[Authorize]` at class or method level).
- **Route params / Query params / Body:** none.
- **Response:** `200` with `AboutPageDTO` (`MyHub.VideoHosting.DTOs/About/AboutPageDTO.cs:9`). The action is declared `ActionResult<string>` (`AboutController.cs:22`) but actually returns the DTO object (`AboutController.cs:24-25`), so the body is a JSON object, not a JSON string.

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `innerHTML` | string | yes (in practice) | Raw HTML. `null` when no row exists yet: the repository returns a new DTO and only sets `InnerHTML` if a row is found (`MyHub.VideoHosting.DAL/Repositories/AboutPageRepository.cs:24-27`). The property name is `InnerHTML` in C#; System.Text.Json camelCase turns it into `innerHTML` (only the first character is lower-cased). |

- **Status codes:**
  - `200` — always on success (including "no row": `{"innerHTML": null}`).
  - `500` — unhandled exception (e.g. DB down); body per global handler (ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`) in Production, developer page in Development).
- **Caching:** None set in code.
- **Example:**
  ```http
  GET /About HTTP/1.1
  Host: api.example.com
  ```
  ```json
  { "innerHTML": "<h1>About us</h1><p>We make films.</p>" }
  ```
- **Notes:**
  - The HTML is returned verbatim and is **not sanitised** anywhere on the read or write path (`AboutPageRepository.cs:22-49`). A client that injects it into the DOM must sanitise it itself.

---

### `PUT /About`
- **Source:** `MyHub.VideoHosting.API/Controllers/AboutController.cs:30`
- **Auth:** `[Authorize(AuthenticationSchemes = AuthSchemes.IdentityApplication, Roles = "admin,ADMIN,Admin")]` (`AboutController.cs:29`) — the **Identity application cookie** scheme (`"Identity.Application"`, `MyHub.VideoHosting.API/Auth/AuthSchemes.cs:11`), **not** the `stac` JWT. The caller must hold any one of the roles `admin`, `ADMIN`, `Admin`. A client that only has the `stac` JWT cookie must first establish the Identity cookie (the comment at `Program.cs:431-434` says `/auth/isAuthenticated` does this).
- **Body:** `AboutPageDTO` (`MyHub.VideoHosting.DTOs/About/AboutPageDTO.cs:9`)

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `innerHTML` | string | yes (implicitly) | The DTOs project has `<Nullable>enable</Nullable>` (`MyHub.VideoHosting.DTOs/MyHub.VideoHosting.DTOs.csproj:9`) and `InnerHTML` is a non-nullable `string` (`AboutPageDTO.cs:11`). With `[ApiController]`, MVC treats it as implicitly `[Required]`, so a missing, `null`, empty or whitespace-only value is refused with a 400 before the action runs (standard ASP.NET Core behavior; not overridden in `Program.cs:500`). Input binding is case-insensitive, so `InnerHTML` and `innerHtml` also bind. |

- **Response:** `200` with a bare JSON boolean (`ActionResult<bool>`, `AboutController.cs:30,34`). It is `true` when EF `SaveChanges` reported at least one row written (`AboutPageRepository.cs:40-41,46-47`). It is `false` when nothing changed, for example a PUT of identical HTML.
- **Status codes:**
  - `200` `true`/`false` — see above.
  - `400` — `application/problem+json` ValidationProblemDetails (from `[ApiController]`) when the body is missing, is not valid JSON, or `innerHTML` is missing or blank. The `if (newContent == null) return BadRequest();` at `AboutController.cs:32` is effectively unreachable, because `[ApiController]` rejects a null `[FromBody]` first.
  - `401` — no valid Identity cookie. Non-HTML `Accept` gets a raw 401 with an empty body. `Accept: text/html` gets a 302 redirect to the login page (`Program.cs:484-489`).
  - `403` — authenticated but not in one of the roles. Raw 403, or a redirect for `Accept: text/html` (`Program.cs:490-495`).
  - `500` — unhandled exception.
- **Caching:** None set in code.
- **Example:**
  ```http
  PUT /About HTTP/1.1
  Host: api.example.com
  Content-Type: application/json
  Cookie: .AspNetCore.Identity.Application=<cookie>

  { "innerHTML": "<h1>About us</h1>" }
  ```
  ```json
  true
  ```
- **Notes / quirks:**
  - The stored HTML is not sanitised (stored-XSS vector if rendered unsanitised; only admins can write it).
  - The `[Authorize]` uses the Identity cookie scheme, unlike most other admin endpoints, which use the JwtBearer `stac` scheme (for example `AboutPromosController.cs:70`).
