# AdminAnnouncements (admin CRUD for announcements)

- **Controller:** `AdminAnnouncementsController` — `MyHub.VideoHosting.API/Controllers/AdminAnnouncementsController.cs`
- **Route prefix:** `/api/admin/announcements` (`AdminAnnouncementsController.cs:39`)
- **Class-level attributes:** `[ApiController]` (`:38`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]` (`:40`). The policy `"Admin"` requires role `"admin"` (`Program.cs:505-506`; `MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:12,17`). The JWT comes from the `stac` cookie, or the `Authorization: Bearer` header when no `stac` cookie is present (`Program.cs:462-470`). No method-level overrides.
- **Error convention:** refusals are JSON `{ "code": "..." }` objects (`:26-31`), except where `[ApiController]` itself answers (ProblemDetails) and for `NotFound()`.
- Reader-side routes are in [Announcements.md](Announcements.md).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/api/admin/announcements` | Admin policy (JwtBearer) | List all announcements (expired included) |
| GET | `/api/admin/announcements/{id}` | Admin policy (JwtBearer) | One announcement |
| POST | `/api/admin/announcements` | Admin policy (JwtBearer) | Create |
| PUT | `/api/admin/announcements/{id}` | Admin policy (JwtBearer) | Replace editable fields |
| DELETE | `/api/admin/announcements/{id}` | Admin policy (JwtBearer) | Delete |

## Enums (all serialize as **strings**: type-level `JsonStringEnumConverter<T>`. Input also accepts integers, because `allowIntegerValues` defaults to true)

| Enum | Members (numeric) | Source |
|---|---|---|
| `AnnouncementKind` | `Release` (0), `Maintenance` (1) | `MyHub.VideoHosting.DTOs/Announcements/AnnouncementKind.cs:32-40` |
| `AnnouncementSeverity` | `Info` (0), `Warning` (1) | `MyHub.VideoHosting.DTOs/Announcements/AnnouncementSeverity.cs:15-23` |
| `AnnouncementAudience` | `Everyone` (0) = any authenticated user; `Subscribers` (1) = open subscription or an active, started entitlement; `AdminOnly` (2) | `MyHub.VideoHosting.DTOs/Announcements/AnnouncementAudience.cs:18-37` |
| `AnnouncementSource` | `Seeded` (0) = from a `.changes` file at startup; `Admin` (1) | `MyHub.VideoHosting.DTOs/Announcements/AnnouncementSource.cs:13-21` |

## `AnnouncementDto` (response shape for every read/write here)
`MyHub.VideoHosting.DTOs/Announcements/AnnouncementDto.cs:12`

| Field | Type | Nullable | Notes |
|---|---|---|---|
| `id` | GUID | no | `:14` |
| `slug` | string | yes | `:20` |
| `kind` | string enum | no | `:22` |
| `title` | object `{lang: string}` (`LocalizedText`) | no | Every language returned whole, e.g. `{"en":"…","pl":"…"}` (`:30`). Keys are language codes and are not camel-cased. |
| `bodyMarkdown` | object `{lang: string}` | no | `:33` |
| `publishFromUtc` | ISO-8601 | no | `:36` |
| `expiresUtc` | ISO-8601 | yes | `:39` |
| `windowStartUtc` / `windowEndUtc` | ISO-8601 | yes | Maintenance window, informational (`:42,45`). |
| `audience` | string enum | no | `:47` |
| `severity` | string enum | no | `:48` |
| `source` | string enum | no | `:49` |
| `createdAtUtc` | ISO-8601 | no | `:50` |
| `createdByUserId` | string | yes | Identity user id of the last admin who wrote the row (`:56`; `AnnouncementService.cs:193-195`). |

## `UpsertAnnouncementRequest` (body for POST and PUT)
`MyHub.VideoHosting.DTOs/Announcements/UpsertAnnouncementRequest.cs:19`. There are no `[Required]` attributes and every reference property is nullable, so `[ApiController]` adds no implicit required checks. Validation is hand-rolled (`AdminAnnouncementsController.cs:134-166`).

| Name | Type | Required | Notes |
|---|---|---|---|
| `slug` | string | no | Trimmed. Blank becomes `null` (`AnnouncementService.cs:259-260`). Must be unique, otherwise `409 slug-taken`. |
| `kind` | `AnnouncementKind` | no | Default `Release` (`:28`). |
| `title` | `{lang: string}` | yes | Must have text in **every** configured `SupportedLanguages` entry. Each value is at most 200 chars after trim, per language (`AdminAnnouncementsController.cs:43,141-145`). Values are trimmed and blanks dropped on save (`AnnouncementService.cs:263-264`). |
| `bodyMarkdown` | `{lang: string}` | yes | Every configured language. Not trimmed (`AnnouncementService.cs:268-269`). |
| `publishFromUtc` | ISO-8601 | no | `null` on create means now. `null` on update keeps the existing value (`AnnouncementService.cs:144,183`). |
| `expiresUtc` | ISO-8601 | no | Must be after `publishFromUtc` when both are sent (`:159-161`). On update, `null` **clears** it. |
| `windowStartUtc` / `windowEndUtc` | ISO-8601 | no | `windowEndUtc >= windowStartUtc` when both are sent (`:162-164`). |
| `audience` | `AnnouncementAudience` | no | Default **`AdminOnly`** (`:52`). |
| `severity` | `AnnouncementSeverity` | no | Default `Info` (`:54`). |

**Validation codes** (400, JSON), checked in this order (`AdminAnnouncementsController.cs:134-166`):
`body-required` → `title-required` (title missing or blank in every language) → `title-too-long` → `body-markdown-required` → `announcement-translation-incomplete` → `expires-before-publish` → `window-ends-before-it-starts`.

The translation refusal has a richer body, `IncompleteTranslationError` (`MyHub.VideoHosting.DTOs/Announcements/AnnouncementTranslationPolicy.cs:23-32`):
```json
{ "code": "announcement-translation-incomplete", "missing": [ { "field": "title", "language": "pl" }, { "field": "bodyMarkdown", "language": "pl" } ] }
```
`field` is `"title"` or `"bodyMarkdown"` (`AnnouncementTranslationPolicy.cs:55,58`). The language list comes from the settings `SupportedLanguages`, cleaned by `LanguagePolicy.SupportedLanguages` (`MyHub.VideoHosting.DTOs/Localization/LanguagePolicy.cs:83-91`, default `["en","pl"]`).

Note: `body-required` is effectively unreachable. `[ApiController]` rejects a missing or `null` JSON body with a 400 ValidationProblemDetails first. Malformed JSON or an unknown enum name also produces ValidationProblemDetails, not `{code}`.

---

### `GET /api/admin/announcements`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminAnnouncementsController.cs:57`
- **Auth:** Admin policy (JwtBearer).
- **Response:** `200`, an array of `AnnouncementDto`, ordered by `publishFromUtc` descending, then `createdAtUtc` descending (`MyHub.VideoHosting.DAL/Repositories/AnnouncementRepository.cs:215-218`). Expired and future items are included. No paging.
- **Status codes:** `200`; `401` (empty body, `WWW-Authenticate: Bearer`); `403` (empty); `500`.
- **Caching:** None set in code.
- **Example:** `GET /api/admin/announcements` returns `[ { "id": "…", "slug": null, "kind": "Release", "title": {"en":"New player","pl":"Nowy odtwarzacz"}, "bodyMarkdown": {"en":"…","pl":"…"}, "publishFromUtc": "2026-10-20T08:00:00Z", "expiresUtc": null, "windowStartUtc": null, "windowEndUtc": null, "audience": "Everyone", "severity": "Info", "source": "Admin", "createdAtUtc": "2026-10-20T07:59:00Z", "createdByUserId": "6c1d…" } ]`

### `GET /api/admin/announcements/{id}`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminAnnouncementsController.cs:62`
- **Auth:** Admin policy (JwtBearer).
- **Route params:** `id` GUID (`{id:guid}`; a non-GUID value gives 404 from routing).
- **Response:** `200` `AnnouncementDto`.
- **Status codes:** `200`; `404` ProblemDetails (`:65`); `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:** `GET /api/admin/announcements/0b9d7a52-5d1e-4f3a-9a77-2b1c3d4e5f60` returns `200` with one `AnnouncementDto` as above.

### `POST /api/admin/announcements`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminAnnouncementsController.cs:74`
- **Auth:** Admin policy (JwtBearer).
- **Body:** `UpsertAnnouncementRequest`. `source` is forced to `Admin`, and `createdByUserId` is set to the caller's `NameIdentifier` claim (`:69-72,168`; `AnnouncementService.cs:150-153`).
- **Response:** `201 Created` with the `AnnouncementDto` and a `Location` header pointing at `GET /api/admin/announcements/{id}` (`CreatedAtAction`, `:83`).
- **Status codes:** `201`; `400` `{code}` (above) or ValidationProblemDetails; `409 {"code":"slug-taken"}` (`:84`); `500` (`StatusCode(500)` for an unexpected outcome, `:85`, or unhandled); `401`/`403`.
- **Caching:** None set in code.
- **Example:**
  ```http
  POST /api/admin/announcements HTTP/1.1
  Content-Type: application/json
  Cookie: stac=<jwt>

  { "kind": "Maintenance", "title": {"en":"Maintenance","pl":"Prace serwisowe"}, "bodyMarkdown": {"en":"Down for 30 min.","pl":"Przerwa 30 min."}, "audience": "Everyone", "severity": "Warning", "windowStartUtc": "2026-11-01T22:00:00Z", "windowEndUtc": "2026-11-01T22:30:00Z" }
  ```
  Returns `201` with the full `AnnouncementDto` (`source: "Admin"`).

### `PUT /api/admin/announcements/{id}`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminAnnouncementsController.cs:102`
- **Auth:** Admin policy (JwtBearer).
- **Route params:** `id` GUID.
- **Body:** `UpsertAnnouncementRequest`. This is a **full replace** of the editable fields, so omitted optional fields reset (e.g. `expiresUtc` cleared, `audience` back to `AdminOnly`) (`AnnouncementService.cs:176-196`). `source` and `createdAtUtc` are preserved. `createdByUserId` becomes the editing admin.
- **Response:** `200` `AnnouncementDto` (`:110`).
- **Status codes:** `200`; `400` as for POST; `404` ProblemDetails (`:111`); `409 {"code":"slug-immutable"}` when a **Seeded** row's slug would change (`:112`; `AnnouncementService.cs:170-171`); `409 {"code":"slug-taken"}` (`:113`); `500`; `401`/`403`.
- **Caching:** None set in code.
- **Example:** `PUT /api/admin/announcements/0b9d…` with the same body shape as POST returns `200` with the updated `AnnouncementDto`.

### `DELETE /api/admin/announcements/{id}`
- **Source:** `MyHub.VideoHosting.API/Controllers/AdminAnnouncementsController.cs:123`
- **Auth:** Admin policy (JwtBearer).
- **Route params:** `id` GUID.
- **Response:** `204 No Content`. Seeded rows can be deleted too, and the seed log row is kept so the deletion survives restarts (`:118-121`).
- **Status codes:** `204`; `404` ProblemDetails (`:125`); `401`/`403`; `500`.
- **Caching:** None set in code.
- **Example:** `DELETE /api/admin/announcements/0b9d…` returns `204`.

## Notes
- Slug uniqueness is check-then-insert (`AnnouncementService.cs:129-130,173-174`). A filtered unique index on `Slug` (where it is not null) exists (`MyHub.VideoHosting.DAL/Contexts/AppDbContext.cs:339`), so a concurrent duplicate that slips past the check surfaces as a DB exception, i.e. a 500 rather than a 409.
- The `title-too-long` check counts characters per language after trim (`AdminAnnouncementsController.cs:144`).
