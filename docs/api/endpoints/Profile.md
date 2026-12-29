# Profile endpoints

- **Controller:** `ProfileController` — `MyHub.VideoHosting.API/Controllers/ProfileController.cs:23`
- **Route prefix:** `/api/profile` (`[Route("api/profile")]`, ProfileController.cs:21)
- **Class-level attributes:** `[ApiController]` (:20), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (:22). Every action requires a valid `stac` JWT (JwtBearer scheme; token read from the `stac` cookie, Program.cs:462-470). No roles are required.
- **[RestrictOrigin]:** not used.
- Reads `AppDbContext` directly; there is no service layer (:29-31).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/api/profile/display-name` | authenticated (JwtBearer) | Read the caller's public display name |
| PUT | `/api/profile/display-name` | authenticated (JwtBearer) | Set or clear the caller's display name |

Implicit auth failures (both endpoints): missing, invalid or expired `stac` → **401** with an empty body and a `WWW-Authenticate: Bearer` header (JwtBearer challenge). The JWT `aud` must equal config `ClientId` (Program.cs:457-458; see Auth.md).

The caller's id comes from the JWT `nameid` claim, which is upper-cased (JwtGenerator.cs:25). It is lower-cased before the DB lookup (:47, :65).

---

### `GET /api/profile/display-name`
- **Source:** `MyHub.VideoHosting.API/Controllers/ProfileController.cs:45`
- **Auth:** authenticated (JwtBearer, class-level :22)
- **Route / query params / body:** none
- **Response 200:** `DisplayNameResponse` (ProfileController.cs:33-36)

| field | type | nullable | notes |
|---|---|---|---|
| `displayName` | string | yes | `null` when never set or cleared. Also `null` if no user row matches the token id (the query is `FirstOrDefaultAsync` on a projection, :50-53). |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | always, once authenticated | `{"displayName": ...}` |
| 401 | JwtBearer failure | empty |
| 401 | token has no `nameid` (:48) — unreachable for tokens minted by this API | ProblemDetails (`Unauthorized()` under `[ApiController]`) |
| 500 | unhandled | Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`) |

- **Caching:** None set in code.
- **Example:**
```http
GET /api/profile/display-name HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
{ "displayName": "Jane D" }
```

---

### `PUT /api/profile/display-name`
- **Source:** `MyHub.VideoHosting.API/Controllers/ProfileController.cs:63`
- **Auth:** authenticated (JwtBearer)
- **Body:** `SetDisplayNameRequest` (ProfileController.cs:38-41), JSON

| name | type | required | notes |
|---|---|---|---|
| `displayName` | string | no | Trimmed (:72). `null`, empty or whitespace **clears** the name (:74-79). Otherwise it must be 2-40 characters after trimming (:26-27, :96-97), must not contain `@` (:98), and must not contain control characters (:99). |

- **Response 200:** `DisplayNameResponse` with the stored value (`null` when cleared) (:78, :86).
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | saved or cleared | `{"displayName": "..."}` / `{"displayName": null}` |
| 400 | missing or empty body → `[ApiController]` model validation (the `[FromBody]` parameter is non-nullable in a nullable-enabled project) | ValidationProblemDetails |
| 400 | validation rule failed (:81-82) | **plain string**: `Display name must be at least 2 characters.` / `Display name must be at most 40 characters.` / `Display name cannot contain '@'.` / `Display name cannot contain control characters.` |
| 400 | `body == null` (:67) | plain string `A body is required`. **[UNVERIFIED]** Probably unreachable, because model validation rejects a missing body first. |
| 401 | JwtBearer failure | empty |
| 401 | no `nameid` claim (:66) | ProblemDetails |
| 404 | no user row for the token id (:70) | plain string `User not found` |
| 500 | unhandled | Production: ProblemDetails (status, generic title, traceId; KAN-149) |

- **Caching:** None set in code.
- **Example:**
```http
PUT /api/profile/display-name HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
Content-Type: application/json

{ "displayName": "  Jane D  " }
```
```json
{ "displayName": "Jane D" }
```
- **Notes:** The display name is the public author label on comments. Per the class comment (:13-19), it is read at projection time, so a rename takes effect on existing comments straight away. Only the caller's own row is ever written; the id comes from the token (:58-61).
