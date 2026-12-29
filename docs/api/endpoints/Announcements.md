# Announcements (reader side of "MyHub news")

- **Controller:** `AnnouncementsController` — `MyHub.VideoHosting.API/Controllers/AnnouncementsController.cs`
- **Route prefix:** `/api/announcements` (`AnnouncementsController.cs:25`)
- **Class-level attributes:** `[ApiController]` (`:24`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (`:26`). Every action needs a valid JWT. The JwtBearer handler reads the `stac` cookie, or the `Authorization: Bearer` header when no `stac` cookie is present (`Program.cs:462-470`). No role is required at the attribute level. **Audience filtering** is done in the service (below).
- There is **no anonymous announcement surface** (`AnnouncementsController.cs:16-18`).
- Admin CRUD is in [AdminAnnouncements.md](AdminAnnouncements.md).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/api/announcements/active` | authenticated (JwtBearer) | Announcements to pop up now (not dismissed, not expired) |
| GET | `/api/announcements/history` | authenticated (JwtBearer) | Paged history, including dismissed and expired ones |
| POST | `/api/announcements/{id}/dismiss` | authenticated (JwtBearer) | Dismiss one announcement for the caller (idempotent) |

## Audience rule (applies to all three)
`AnnouncementService.ResolveAudiencesAsync` (`MyHub.VideoHosting.Services/Announcements/AnnouncementService.cs:207-232`) reads **live DB state**, not JWT claims:
- every authenticated caller → `Everyone`;
- admin (role `admin`/`ADMIN` in the DB, `MyHub.VideoHosting.DAL/Repositories/UsersRepository.cs:168-176`) → also `AdminOnly` and `Subscribers`;
- a non-admin with an open subscription **or** at least one entitlement that is not withdrawn and whose `AccessFromUtc` is set and `<= now` → also `Subscribers` (`AnnouncementService.cs:246-257`).

## Enums used on the wire
All of these carry a type-level `JsonStringEnumConverter<T>`, so they serialize as **strings**:

| Enum | Members (numeric value) | Source |
|---|---|---|
| `AnnouncementKind` | `Release` (0), `Maintenance` (1) | `MyHub.VideoHosting.DTOs/Announcements/AnnouncementKind.cs:32-40` |
| `AnnouncementSeverity` | `Info` (0), `Warning` (1) | `MyHub.VideoHosting.DTOs/Announcements/AnnouncementSeverity.cs:15-23` |

---

### `GET /api/announcements/active`
- **Source:** `MyHub.VideoHosting.API/Controllers/AnnouncementsController.cs:51`
- **Auth:** authenticated (JwtBearer).
- **Query params:**

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `lang` | string | no | Lowercase ISO 639-1 code. Absent or unsupported falls back to the instance `DefaultLanguage`, never a 400 (`AnnouncementService.cs:52-56`; `LanguagePolicy.ResolveRequested`, `MyHub.VideoHosting.DTOs/Localization/LanguagePolicy.cs:108-114`). Per field, `LocalizedText.Resolve` then falls back to the default language, then to any language that has text (`MyHub.VideoHosting.DTOs/Localization/LocalizedText.cs:84-91`). |

- **Response:** `200`, a JSON array of `ActiveAnnouncementDto` (`MyHub.VideoHosting.DTOs/Announcements/ActiveAnnouncementDto.cs:12`). Usually `[]`.

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `id` | GUID | no | Post it back to `/dismiss` (`:15`). |
  | `slug` | string | yes | Optional stable key (`:17`). |
  | `kind` | string enum `AnnouncementKind` | no | `"Release"` or `"Maintenance"` (`:18`). |
  | `title` | string | no | Already resolved to one language (`:26`). |
  | `bodyMarkdown` | string | no | Markdown in the resolved language. **Not sanitised server-side**: the renderer must not execute HTML in it (`:28-33`). |
  | `severity` | string enum `AnnouncementSeverity` | no | `"Info"` or `"Warning"` (`:35`). |
  | `publishFromUtc` | string (ISO-8601) | no | (`:36`) |
  | `expiresUtc` | string (ISO-8601) | yes | `null` = never expires (`:37`). |
  | `windowStartUtc` | string (ISO-8601) | yes | Maintenance window start. Informational only (`:38`; meaning per `AnnouncementDto.cs:40-42`). |
  | `windowEndUtc` | string (ISO-8601) | yes | Maintenance window end (`:39`). |

- **Selection & order:** audience in the caller's set, `publishFromUtc <= now`, (`expiresUtc` null or `> now`), not dismissed by this caller. Ordered by severity descending (`Warning` first), then `publishFromUtc` descending (`MyHub.VideoHosting.DAL/Repositories/AnnouncementRepository.cs:46-55`).
- **Status codes:**
  - `200` — array.
  - `401` — no or invalid JWT (empty body, `WWW-Authenticate: Bearer`). Also when the JWT has no `NameIdentifier` claim: `Unauthorized()` (`AnnouncementsController.cs:53-54`), which under `[ApiController]` becomes a ProblemDetails body.
  - `500` — unhandled.
- **Caching:** set manually: `Cache-Control: private, max-age=60` (`AnnouncementsController.cs:61`). The language is varied through the query string, not `Accept-Language` (`:41-48`).
- **Example:**
  ```http
  GET /api/announcements/active?lang=pl HTTP/1.1
  Host: api.example.com
  Cookie: stac=<jwt>
  ```
  ```json
  [
    {
      "id": "0b9d7a52-5d1e-4f3a-9a77-2b1c3d4e5f60",
      "slug": "maint-2026-11",
      "kind": "Maintenance",
      "title": "Prace serwisowe",
      "bodyMarkdown": "Serwis będzie niedostępny przez **30 minut**.",
      "severity": "Warning",
      "publishFromUtc": "2026-10-22T08:00:00Z",
      "expiresUtc": "2026-11-02T00:00:00Z",
      "windowStartUtc": "2026-11-01T22:00:00Z",
      "windowEndUtc": "2026-11-01T22:30:00Z"
    }
  ]
  ```

---

### `GET /api/announcements/history`
- **Source:** `MyHub.VideoHosting.API/Controllers/AnnouncementsController.cs:88`
- **Auth:** authenticated (JwtBearer).
- **Query params:**

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `take` | int | no | Default 50. Clamped to 100. A value `<= 0` means 50 (`AnnouncementService.cs:59-60,70`). A non-integer value fails model binding, so a 400 ValidationProblemDetails. |
  | `cursor` | string | no | Opaque; echo the previous page's `nextCursor`. A malformed value gives `400 {"code":"invalid-cursor"}` (`AnnouncementsController.cs:94-96`). Internally it is base64url of `"{ticks}:{guidN}"` (`MyHub.VideoHosting.DTOs/Announcements/AnnouncementHistoryCursor.cs:29-30`), but clients must not construct it. |
  | `lang` | string | no | Same as `/active`. |

- **Response:** `200`, `AnnouncementHistoryPage` (`MyHub.VideoHosting.DTOs/Announcements/AnnouncementHistoryPage.cs:11`)

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `items` | array of `AnnouncementHistoryItemDto` | no | See below (`:13`). |
  | `nextCursor` | string | yes | `null` on the last page (`:20`; `AnnouncementService.cs:91-99`). |

  `AnnouncementHistoryItemDto` (`MyHub.VideoHosting.DTOs/Announcements/AnnouncementHistoryItemDto.cs:18`):

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `id` | GUID | no | `:21` |
  | `kind` | string enum | no | `:23` |
  | `title` | string | no | Resolved language (`:29`). |
  | `bodyMarkdown` | string | no | Resolved language (`:36`). |
  | `severity` | string enum | no | `:38` |
  | `publishFromUtc` | ISO-8601 | no | `:39` |
  | `expiresUtc` | ISO-8601 | yes | Expired items are **included** (`:45`; repo `AnnouncementRepository.cs:101-104`). |
  | `windowStartUtc` / `windowEndUtc` | ISO-8601 | yes | `:47-48` |
  | `dismissedAtUtc` | ISO-8601 | yes | When this caller dismissed it, or `null` (`:54`). |

  Note: unlike `/active`, history items have **no `slug`**.
- **Order:** `publishFromUtc` descending, then `id` descending (.NET `Guid` comparer, applied in memory) (`AnnouncementRepository.cs:163-173`). Only items with `publishFromUtc <= now` are returned. Audience is evaluated at **read time**, so a newly promoted admin sees older `AdminOnly` items (`AnnouncementsController.cs:78-83`).
- **Status codes:** `200`. `400 {"code":"invalid-cursor"}` (JSON). `400` ValidationProblemDetails for a non-integer `take`. `401` as above. `500`.
- **Caching:** none. The code deliberately sets no header (`AnnouncementsController.cs:98-100`).
- **Example:**
  ```http
  GET /api/announcements/history?take=2&lang=en HTTP/1.1
  Cookie: stac=<jwt>
  ```
  ```json
  {
    "items": [
      { "id": "0b9d7a52-5d1e-4f3a-9a77-2b1c3d4e5f60", "kind": "Release", "title": "New player", "bodyMarkdown": "We shipped a new player.", "severity": "Info", "publishFromUtc": "2026-10-20T08:00:00Z", "expiresUtc": null, "windowStartUtc": null, "windowEndUtc": null, "dismissedAtUtc": "2026-10-20T09:12:44Z" }
    ],
    "nextCursor": "NjM4OTk5OTk5OTk5OTk5OTk5OjBiOWQ3YTUy"
  }
  ```

---

### `POST /api/announcements/{id}/dismiss`
- **Source:** `MyHub.VideoHosting.API/Controllers/AnnouncementsController.cs:113`
- **Auth:** authenticated (JwtBearer).
- **Route params:**

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `id` | GUID (`{id:guid}` constraint) | yes | A non-GUID value does not match the route, so a 404. |

- **Body:** none.
- **Response:** `204 No Content`.
- **Status codes:**
  - `204` — dismissed, or already dismissed (idempotent: `AnnouncementRepository.cs:183-188`).
  - `404` ProblemDetails — the announcement does not exist **or** its audience is not in the caller's set. The two cases are deliberately indistinguishable (`AnnouncementsController.cs:108-110`; `AnnouncementService.cs:103-118`).
  - `401` — as above.
  - `500` — unhandled.
- **Caching:** None set in code.
- **Example:**
  ```http
  POST /api/announcements/0b9d7a52-5d1e-4f3a-9a77-2b1c3d4e5f60/dismiss HTTP/1.1
  Cookie: stac=<jwt>
  ```
  `HTTP/1.1 204 No Content`
- **Notes:** dismissing an announcement that is in your audience but not yet published or already expired also succeeds. The service checks only existence and audience (`AnnouncementService.cs:107-117`). After a dismiss, `/active` may still show the item for up to 60 s because of the browser cache header.
