# AdminModeration

- **Controller:** `AdminModerationController` (`MyHub.VideoHosting.API/Controllers/AdminModerationController.cs:23`)
- **Route prefix:** `api/admin/moderation` (`:21`)
- **Class-level attributes:** `[ApiController]` (`:20`), `[Route("api/admin/moderation")]` (`:21`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]` (`:22`).
- **[RestrictOrigin]:** not used.

All actions inherit the class-level auth: **JwtBearer** scheme (token from the `stac` cookie, else `Authorization: Bearer`; `MyHub.VideoHosting.API/Program.cs:462-470`) and the **Admin** policy = `RequireRole("admin")` (`Program.cs:505-506`). Unauthenticated → 401 (empty body); authenticated non-admin → 403 (empty body).

Purpose: operational status and per-instance OpenAI key management for comment moderation, which fails open (`:12-19`). See [Comments.md](Comments.md) for how moderation is applied to `POST /api/comments`.

## Summary

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/api/admin/moderation/status` | Admin policy (JwtBearer) | Live moderation status (cached 5 min) |
| PUT | `/api/admin/moderation/api-key` | Admin policy (JwtBearer) | Probe then store this instance's OpenAI key (write-only) |
| DELETE | `/api/admin/moderation/api-key` | Admin policy (JwtBearer) | Remove the stored key (fall back to config key) |

## Caching

No HTTP caching headers set in code for any action. Server-side, the status probe result is cached in `IMemoryCache` for 5 minutes (`MyHub.VideoHosting.Services/ContentModeration/OpenAIModerationService.cs:149-150`, `:171-175`); the "no key" result is never cached (`:166-169`).

---

### `GET /api/admin/moderation/status`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminModerationController.cs:44`
- **Auth:** Admin policy (JwtBearer), class-level.
- **Params / Body:** none.
- **Response:** `200` — `ModerationStatus` record (`MyHub.VideoHosting.Contracts/Services/IContentModerationService.cs:26-45`).

| field | type | nullable | notes |
|---|---|---|---|
| `status` | string | no | `"active"` or `"inactive"` (`:28-29`) |
| `reason` | string | yes | `null` when active; else `"no-key"`, `"key-rejected"`, `"unreachable"` (`:30-32`) |
| `model` | string | no | Config `OpenAI:ModerationModel`, default `"omni-moderation-latest"` (`OpenAIModerationService.cs:161`) |
| `configured` | boolean | no | Computed: `reason != "no-key"` (`IContentModerationService.cs:44`). Serialized because it is a public get-only property (System.Text.Json default). |

- **How status is derived** (`OpenAIModerationService.cs:159-232`): the key is resolved (stored per-instance secret first, then config `OpenAI:ApiKey`, per `:29-31`); no key → `inactive/no-key`; otherwise POSTs a fixed benign input `"ping"` to OpenAI moderation: 2xx → `active`; 401/403 → `inactive/key-rejected`; any other status or exception → `inactive/unreachable`. The payload never contains the key.
- **Status codes:** 200; 401; 403; 500 on unhandled exception (Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`)).
- **Caching:** None set in code (server-side 5-min memory cache, see above).
- **Example:**
```http
GET /api/admin/moderation/status HTTP/1.1
Host: api.example.com
Cookie: stac=<admin-jwt>
```
```json
{ "status": "inactive", "reason": "unreachable", "model": "omni-moderation-latest", "configured": true }
```

### `PUT /api/admin/moderation/api-key`
- **Source:** `AdminModerationController.cs:68`
- **Auth:** Admin policy (JwtBearer), class-level.
- **Body:** `SetModerationApiKeyRequest` (nested class, `AdminModerationController.cs:112-115`)

| name | type | required | notes |
|---|---|---|---|
| `apiKey` | string | yes (checked in code, not by model validation — the property is `string?`, `:114`) | Trimmed (`:70`). Write-only; never echoed. |

- **Behaviour:** probes the candidate key with the same probe as `status` (without touching the cache) (`:74`; `OpenAIModerationService.cs:186-194`). Only if not rejected/unreachable, stores it encrypted via ASP.NET Data Protection under secret name `OpenAI:ApiKey` (`:80-84`; `MyHub.VideoHosting.Contracts/Services/IInstanceSecretStore.cs:14`; `MyHub.VideoHosting.Services/Secrets/InstanceSecretStore.cs:66`), recording the admin's user id, then invalidates the status cache (`:88`). The stored key takes precedence over the config key for moderation and translation (`:48-50`).
- **Response / Status codes:**
  - 204 — stored.
  - 400 — `{ "code": "api-key-required" }` — missing/blank key (`:71-72`).
  - 400 — `{ "code": "key-rejected" }` — provider returned 401/403; not stored (`:75-76`).
  - 503 — `{ "code": "provider-unreachable" }` — probe could not confirm the key; not stored (`:77-78`).
  - 400 — ProblemDetails if the body is absent/unparseable JSON (the `[FromBody]` parameter is non-nullable; `[ApiController]` + `<Nullable>enable</Nullable>` at `MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj:8`).
  - 401 / 403 — auth.
  - 500 — unhandled exception (e.g. DB failure while saving).
- **Caching:** None set in code.
- **Example:**
```http
PUT /api/admin/moderation/api-key HTTP/1.1
Host: api.example.com
Content-Type: application/json
Cookie: stac=<admin-jwt>

{ "apiKey": "<your-openai-key>" }
```
`HTTP/1.1 204 No Content`

### `DELETE /api/admin/moderation/api-key`
- **Source:** `AdminModerationController.cs:99`
- **Auth:** Admin policy (JwtBearer), class-level.
- **Params / Body:** none.
- **Behaviour:** deletes the stored per-instance key (`:101`) and invalidates the status cache (`:102`). Moderation then falls back to the config `OpenAI:ApiKey` value (`:92-96`); if that is also absent, moderation fails open (no moderation).
- **Status codes:** 204 always on success — idempotent whether or not a key was stored (`:96`, `:103`); 401; 403; 500.
- **Caching:** None set in code.
- **Example:**
```http
DELETE /api/admin/moderation/api-key HTTP/1.1
Host: api.example.com
Cookie: stac=<admin-jwt>
```
`HTTP/1.1 204 No Content`
