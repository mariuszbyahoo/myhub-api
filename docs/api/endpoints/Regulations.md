# Regulations endpoints (Terms of Service and Privacy Policy HTML)

- **Controller:** `RegulationsController` — `MyHub.VideoHosting.API/Controllers/RegulationsController.cs:12`
- **Route prefix:** `/regulations` (`[Route("[controller]")]`, RegulationsController.cs:10; case-insensitive)
- **Class-level attributes:** `[ApiController]` (:11). There is no class-level `[Authorize]`: the GETs are anonymous and the PUTs carry their own admin `[Authorize]`.
- **[RestrictOrigin]:** not used.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/regulations/regulations` | anonymous | Get the site regulations (terms) HTML |
| PUT | `/regulations/regulations` | role `admin` (JwtBearer) | Replace the regulations HTML |
| GET | `/regulations/privacyPolicy` | anonymous | Get the privacy-policy HTML |
| PUT | `/regulations/privacyPolicy` | role `admin` (JwtBearer) | Replace the privacy-policy HTML |

Both documents are singletons (first row of `Regulations` / `PrivacyPolicies`, `MyHub.VideoHosting.DAL/Repositories/RegulationsRepository.cs:26`, :42, :57, :74). On startup, `MigrateAndPopulateDatabase` seeds Polish default HTML for both when they are missing (`MyHub.VideoHosting.DAL.Config/DALExtensions.cs:149-164`). In a normally booted instance the GETs therefore return content.

Both DTOs have one field:
- `WebsiteRegulationsDTO` — `MyHub.VideoHosting.DTOs/Regulations/WebsiteRegulationsDTO.cs:9-12`
- `WebsitePrivacyPolicyDTO` — `MyHub.VideoHosting.DTOs/Regulations/WebsitePrivacyPolicyDTO.cs:9-12`

| field | type | nullable | notes |
|---|---|---|---|
| `htmlContent` | string | in responses: yes (see PUT quirk). In requests: implicitly required (non-nullable in a nullable-enabled project, **[UNVERIFIED at runtime]**). | Raw HTML (Quill-editor markup, e.g. `ql-align-center` classes, DALExtensions.cs:155). **Not sanitized** on read or write: the client must sanitize before injecting it into the DOM. |

---

### `GET /regulations/regulations`
- **Source:** `MyHub.VideoHosting.API/Controllers/RegulationsController.cs:22`
- **Auth:** anonymous
- **Params / body:** none
- **Response 200:** `WebsiteRegulationsDTO`
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | row exists | `{"htmlContent": "..."}` |
| 204 | no row (repo returns `null`, RegulationsRepository.cs:43-46) | empty |
| 500 | unhandled | Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`) |

- **Caching:** None set in code.
- **Example:**
```http
GET /regulations/regulations HTTP/1.1
Host: api.example.com
```
```json
{ "htmlContent": "<h1 class=\"ql-align-center\">Regulamin</h1><p>...</p>" }
```

---

### `PUT /regulations/regulations`
- **Source:** `MyHub.VideoHosting.API/Controllers/RegulationsController.cs:30`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]` (:29)
- **Body:** `WebsiteRegulationsDTO` — `{ "htmlContent": "<p>...</p>" }`
- **Behaviour:** upsert of the first row (RegulationsRepository.cs:72-87).
- **Response 200:** `WebsiteRegulationsDTO`
  - `{"htmlContent": "<stored html>"}` when the save changed something (:82-85).
  - `{"htmlContent": null}` when the submitted HTML equals the stored HTML (no rows changed, :86). This is not an error.
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | saved / unchanged | see above |
| 400 | missing or invalid body, or `htmlContent` null | ValidationProblemDetails |
| 401 | no or invalid `stac` | empty |
| 403 | authenticated but not admin | empty |
| 500 | unhandled | Production: ProblemDetails (status, generic title, traceId; KAN-149) |

- **Caching:** None set in code.
- **Example:**
```http
PUT /regulations/regulations HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
Content-Type: application/json

{ "htmlContent": "<h1>Terms</h1><p>Updated 2026-10-01</p>" }
```
```json
{ "htmlContent": "<h1>Terms</h1><p>Updated 2026-10-01</p>" }
```

---

### `GET /regulations/privacyPolicy`
- **Source:** `MyHub.VideoHosting.API/Controllers/RegulationsController.cs:38`
- **Auth:** anonymous
- **Params / body:** none
- **Response 200:** `WebsitePrivacyPolicyDTO` `{"htmlContent": "..."}`
- **Status codes:** 200 when the row exists; 204 when there is no row (RegulationsRepository.cs:26-30); 500 on an unhandled error (Production: ProblemDetails (status, generic title, traceId; KAN-149)).
- **Caching:** None set in code.
- **Example:**
```http
GET /regulations/privacyPolicy HTTP/1.1
Host: api.example.com
```
```json
{ "htmlContent": "<h3 class=\"ql-align-center\">Polityka prywatności i plików cookies</h3>..." }
```

---

### `PUT /regulations/privacyPolicy`
- **Source:** `MyHub.VideoHosting.API/Controllers/RegulationsController.cs:46`
- **Auth:** `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]` (:45)
- **Body:** `WebsitePrivacyPolicyDTO` — `{ "htmlContent": "..." }`
- **Behaviour / response / status codes:** identical to `PUT /regulations/regulations`, using `RegulationsRepository.UpdatePrivacyPolicy` (RegulationsRepository.cs:55-70). It returns `{"htmlContent": null}` when nothing changed (:69).
- **Caching:** None set in code.
- **Example:**
```http
PUT /regulations/privacyPolicy HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
Content-Type: application/json

{ "htmlContent": "<h3>Privacy</h3><p>...</p>" }
```
```json
{ "htmlContent": "<h3>Privacy</h3><p>...</p>" }
```

- **Notes:** The route segment is `privacyPolicy` (camelCase). Routing is case-insensitive, so `/regulations/privacypolicy` also matches.
