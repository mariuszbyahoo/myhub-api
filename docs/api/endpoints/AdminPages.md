# AdminPages (Section Engine authoring)

- **Controller:** `AdminPagesController` — `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs`
- **Route prefix:** `/admin/pages` (`AdminPagesController.cs:30`)
- **Class-level attributes:** `[ApiController]` (`:31`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]` (`:32`). The policy `"Admin"` requires role `"admin"` (`Program.cs:505-506`; `MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:12,17`). The JWT comes from the `stac` cookie, or the `Authorization: Bearer` header when no `stac` cookie is present (`Program.cs:462-470`). No method-level overrides.
- **Common auth failures:** `401` (empty body, `WWW-Authenticate: Bearer`), `403` (empty body).
- The page document and section schema are in [Pages.md](Pages.md#page-document-schema-used-by-pagesslugdoc-and-the-admin-draft-endpoints).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/admin/pages` | Admin policy (JwtBearer) | List all pages (summaries) |
| GET | `/admin/pages/promo-films` | Admin policy (JwtBearer) | Film picker for VideoShowcase (promo-marked 2D films) |
| POST | `/admin/pages` | Admin policy (JwtBearer) | Create an unpublished page |
| GET | `/admin/pages/{slug}/draft` | Admin policy (JwtBearer) | Read the draft document |
| PUT | `/admin/pages/{slug}/draft` | Admin policy (JwtBearer) | Replace the draft sections |
| PATCH | `/admin/pages/{slug}/meta` | Admin policy (JwtBearer) | Update title/SEO/nav settings (live immediately) |
| POST | `/admin/pages/{slug}/publish` | Admin policy (JwtBearer) | Copy draft to published, bust caches |
| DELETE | `/admin/pages/{slug}` | Admin policy (JwtBearer) | Delete the page |
| GET | `/admin/pages/{slug}/preview` | Admin policy (JwtBearer) | Server-render the draft as HTML |

---

### `GET /admin/pages`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:53`
- **Response:** `200`, an array of `PageSummary` (`MyHub.VideoHosting.DTOs/Pages/PageSummary.cs:8`), with the home page first and the rest ordered by slug (`MyHub.VideoHosting.Services/PageService.cs:88-104`):

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `slug` | string | no | `:10` |
  | `title` | string | no | `:11` |
  | `isHome` | bool | no | `:12` |
  | `isPublished` | bool | no | `PublishedAt != null` (`:13`). |
  | `updatedAt` | ISO-8601 | no | `:14` |
  | `publishedAt` | ISO-8601 | yes | `:15` |

- **Status codes:** `200`; `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:** `[ { "slug": "home", "title": "Home", "isHome": true, "isPublished": true, "updatedAt": "2026-10-20T10:00:00Z", "publishedAt": "2026-10-20T10:00:00Z" } ]`

### `GET /admin/pages/promo-films`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:57`
- **Response:** `200`, an array of `ShowcaseFilmDto` (`MyHub.VideoHosting.DTOs/Pages/ShowcaseFilmDto.cs:7`): `id` GUID, `title` string, `posterUrl` string? (`{Storage:R2:PublicBaseUrl}/thumbnails/{name}` or null — `MyHub.VideoHosting.API/Marketing/ShowcasePoster.cs:11-16`). Only promo-marked films with format `TwoD`, in promo position order (`MyHub.VideoHosting.DAL/Repositories/AboutPromoRepository.cs:105-115`).
- **Status codes:** `200`; `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:** `[ { "id": "3f1c2b8e-…", "title": "Trailer", "posterUrl": "https://media.example.com/thumbnails/3f1c.jpg" } ]`

### `POST /admin/pages`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:71`
- **Body:** `CreatePageRequest` (`MyHub.VideoHosting.DTOs/Pages/CreatePageRequest.cs:4`)

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `slug` | string | yes | Trimmed, then it must match `^[a-z0-9_-]+$` (`MyHub.VideoHosting.DTOs/Pages/SlugRules.cs:17,20-21`). Unique. |
  | `title` | string | yes | Free text. |

- **Response:** `201 Created`, **empty body**, with `Location: /admin/pages/{slug}` (`:82`). No GET is mapped at exactly that path; use `/admin/pages/{slug}/draft`. The new page has an empty draft, is unpublished and is never home (`PageService.cs:114-122`).
- **Status codes:**
  - `201`.
  - `400` text/plain `"slug/category may contain only a-z, 0-9, - and _"` (`SlugRules.cs:15`; `:76-77`).
  - `400` ValidationProblemDetails: both properties are non-nullable `string` in a nullable-enabled project, so with `[ApiController]` a missing, empty or whitespace `slug`/`title` is refused before the action runs. The action's own `"slug and title are required."` (`:73-74,84`) is therefore effectively unreachable.
  - `409` text/plain `"A page with slug '{slug}' already exists."` (`:83`). A concurrent duplicate that slips past the check hits the unique index (`MyHub.VideoHosting.DAL/Contexts/AppDbContext.cs:273`), giving a 500.
  - `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:**
  ```http
  POST /admin/pages HTTP/1.1
  Content-Type: application/json
  Cookie: stac=<jwt>

  { "slug": "faq", "title": "FAQ" }
  ```
  `HTTP/1.1 201 Created` with `Location: /admin/pages/faq`

### `GET /admin/pages/{slug}/draft`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:90`
- **Route params:** `slug` string (exact, case-sensitive DB match — `PageService.cs:130`).
- **Response:** `200 application/json`, `PublishedPage` shape built from the **draft** (`PageService.cs:127-146`), serialized with `SectionJson.Options` (string enums, `"type"` discriminators) (`:95`).
- **Status codes:** `200`; `404` ProblemDetails (`:93`); `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:** same shape as `GET /pages/{slug}/doc` in [Pages.md](Pages.md).

### `PUT /admin/pages/{slug}/draft`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:100`
- **Body:** a raw JSON **array of `Section`** (not wrapped in an object), read directly from the request stream and deserialized with `SectionJson.Options` (`:102-114`). Each element needs a `"type"` discriminator (order within the object does not matter). Enums are accepted as strings (or as integers, since the global `JsonStringEnumConverter` allows them). There is no MVC model binding or validation, and no `Content-Type` check. A body of `null` saves an empty draft (`:116`).
- **Response:** `204 No Content`. Only the draft changes; public pages are unaffected until publish (`PageService.cs:148-158`).
- **Status codes:**
  - `204`.
  - `400` text/plain `"Body must be a JSON array of sections."` on `JsonException` (`:111-114`).
  - `404` ProblemDetails for an unknown slug (`:117`).
  - `500` **[UNVERIFIED]**: an element **without** a `"type"` discriminator makes System.Text.Json try to build the abstract `Section`. That likely throws `NotSupportedException`, which this action does not catch (only `JsonException` is caught). Not run.
  - `401`/`403`.
- **Caching:** None set in code.
- **Example:**
  ```http
  PUT /admin/pages/faq/draft HTTP/1.1
  Content-Type: application/json
  Cookie: stac=<jwt>

  [ { "type": "richText", "heading": "Hello", "body": "First paragraph.\n\nSecond." } ]
  ```
  `HTTP/1.1 204 No Content`

### `PATCH /admin/pages/{slug}/meta`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:123`
- **Body:** `UpdatePageMetaRequest` (`MyHub.VideoHosting.DTOs/Pages/UpdatePageMetaRequest.cs:8`). Despite the PATCH verb this is a **full replace** of these fields (`PageService.cs:195-203`):

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `title` | string | yes | Non-nullable, so implicitly required: a missing or blank value gives a ValidationProblemDetails 400 (`:10`). |
  | `metaDescription` | string | no | Blank is stored as `null`. |
  | `ogImageKey` | string | no | Blank is stored as `null`. |
  | `renderMode` | `PageRenderMode` | no | Property-level `[JsonConverter(typeof(JsonStringEnumConverter))]` (`:18-19`): accepts `"InAppCsr"`/`"MarketingSsr"` **or** 0/1. Default `InAppCsr`. |
  | `showInNav` | bool | no | Default `false`. |
  | `navOrder` | int | no | Default `0`. |
  | `navCategory` | string | no | Trimmed. Must be empty or match `^[a-z0-9_-]+$`, otherwise 400 text/plain (`AdminPagesController.cs:128-129`). |

  `cleanUrl` cannot be set here (`UpdatePageMetaRequest.cs:5-7`).
- **Response:** `204`. Evicts the `page:{slug}` and `pages:nav` output-cache tags (`:133,136`) and the in-memory cache (`PageService.cs:206`). Takes effect on the published page **immediately**, without a publish.
- **Status codes:** `204`; `400` text/plain (slug rule message) or ValidationProblemDetails; `404` ProblemDetails (`:132`); `401`/`403`; `500`.
- **Caching:** None set in code (the action evicts server caches).
- **Example:**
  ```json
  { "title": "FAQ", "metaDescription": "Answers", "ogImageKey": null, "renderMode": "InAppCsr", "showInNav": true, "navOrder": 1, "navCategory": null }
  ```
  `HTTP/1.1 204 No Content`

### `POST /admin/pages/{slug}/publish`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:142`
- **Body:** none.
- **Response:** `204`. Copies the draft to the published document, sets `publishedAt`/`updatedAt` (`PageService.cs:160-175`), and evicts the `page:{slug}` and `pages:nav` tags (`:146,149`).
- **Status codes:** `204`; `404` ProblemDetails; `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:** `POST /admin/pages/faq/publish` returns `204`.

### `DELETE /admin/pages/{slug}`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:155`
- **Response:** `204`. Removes the row and evicts caches (`:157-163`). Deleting the home page is not prevented in code.
- **Status codes:** `204`; `404` ProblemDetails; `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:** `DELETE /admin/pages/faq` returns `204`.

### `GET /admin/pages/{slug}/preview`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminPagesController.cs:168`
- **Response:** `200 text/html; charset=utf-8`, the **draft** rendered through the same `SectionRenderer` (`:170-173`), without the entry-notice overlay.
- **Status codes:** `200`; `404` ProblemDetails; `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:** `GET /admin/pages/faq/preview` returns `200` with HTML.

## Notes
- Because `/admin/pages/{slug}/preview` needs the JWT, a plain browser navigation to it works only if the `stac` cookie is sent to the API host.
- **Seed clobber risk:** the startup seeds re-write the `showcase` and `about` pages (draft and publish, plus meta for `about`) whenever the settings guards `showcaseSeededV1`/`aboutSeededV1` are false (`MyHub.VideoHosting.DAL.Config/DALExtensions.cs:231-248,266-278`). A `PUT /Settings` that omits those flags resets them (see [Settings.md](Settings.md)), and the next restart then overwrites editor changes to those pages.
