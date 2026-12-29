# EntryNotice (entry-notice overlay HTML fragment)

- **Controller:** `EntryNoticeController` — `MyHub.VideoHosting.API/Controllers/EntryNoticeController.cs`
- **Route prefix:** `/entry-notice` (`EntryNoticeController.cs:13`)
- **Class-level attributes:** `[ApiController]` (`:12`), `[AllowAnonymous]` (`:14`).

The **entry notice** is a per-instance screen that a visitor must acknowledge before entering the site. The code says explicitly that it is **not age verification** (`MyHub.VideoHosting.DTOs/Settings/EntryNoticeModel.cs:10-14`; `MyHub.VideoHosting.API/Helpers/EntryNoticeRenderer.cs:44`). Its configuration (JSON) is also exposed as `entryNotice` on `GET /Settings/public` (see [../public-config.md](../public-config.md)). This endpoint returns the **server-rendered HTML** for it, for an nginx SSI include (`EntryNoticeController.cs:7-11`).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/entry-notice/fragment` | anonymous | Overlay HTML for this visitor, or an empty body |

---

### `GET /entry-notice/fragment`
- **Source:** `MyHub.VideoHosting.API/Controllers/EntryNoticeController.cs:30`
- **Auth:** anonymous (class-level `[AllowAnonymous]`, `:14`).
- **Query params:**

  | Name | Type | Required | Notes |
  |---|---|---|---|
  | `lang` | string | no | Language to render. It is used only if it is one of the instance's `SupportedLanguages`, after trim and lower-casing. Otherwise the first supported language from `Accept-Language` (by quality) is used, and failing that the instance `DefaultLanguage` (`EntryNoticeRenderer.cs:139-158`). |

- **Request cookie read:** `entry_notice_ack` (`EntryNoticeRenderer.cs:50`). If its value parses as an integer equal to the current notice `version`, the visitor counts as having acknowledged (`EntryNoticeRenderer.cs:122-125`). **The API never sets this cookie.** The client script `entry-notice.js` does (`EntryNoticeRenderer.cs:34-35,49`).
- **Response:** always `200`, `Content-Type: text/html; charset=utf-8` (`EntryNoticeController.cs:36`).
  - **Empty body** when the notice is disabled, or when the visitor's ack cookie matches the current version (`EntryNoticeRenderer.cs:98-103`).
  - Otherwise an HTML fragment (`EntryNoticeRenderer.cs:166-201`):
    - `<div id="entry-notice" role="dialog" aria-modal="true" aria-labelledby="entry-notice-title" data-version="{version}" data-decline-url="{url or empty}">`
    - an inline `<style>` (constant; it uses `--c-*` design tokens with fallbacks — `EntryNoticeRenderer.cs:64-76`)
    - `<h1 id="entry-notice-title">`, then one `<p>` per blank-line-separated paragraph, with single newlines turned into `<br>`
    - `<button type="button" data-entry-notice="ack">` and, if a decline label resolves to text, `<button type="button" data-entry-notice="decline">`
    - `<script src="{first ClientUrl origin}/entry-notice.js" defer></script>`, i.e. the behaviour is loaded from the **SPA's** origin (`EntryNoticeRenderer.cs:93,199,210-214`).
  - Every admin string is HTML-encoded (`EntryNoticeRenderer.cs:80,187-196`). The decline URL is re-validated and emitted empty when it is unsafe (`:177-179`). If the title or acknowledge label is empty in every language, the fallbacks are `"Notice"` / `"Continue"` (`:55-56,168-171`). Each field resolves independently: requested language, then default language, then any language that has text (`:166-173`; `LocalizedText.Resolve`, `MyHub.VideoHosting.DTOs/Localization/LocalizedText.cs:84-91`).
- **Status codes:** `200` only (plus `500` on an unhandled exception).
- **Caching:** set manually: `Cache-Control: private, no-store` and `Vary: Cookie` (`EntryNoticeController.cs:33-34`).
- **Example:**
  ```http
  GET /entry-notice/fragment?lang=en HTTP/1.1
  Host: api.example.com
  ```
  ```html
  <div id="entry-notice" role="dialog" aria-modal="true" aria-labelledby="entry-notice-title" data-version="2" data-decline-url="https://www.example.org/">
  <style>html{overflow:hidden}#entry-notice{...}</style>
  <div class="entry-notice__panel">
  <h1 id="entry-notice-title">Before you continue</h1>
  <p>This site contains material some visitors may find disturbing.</p>
  <button type="button" data-entry-notice="ack">Enter</button>
  <button type="button" data-entry-notice="decline">Leave</button>
  </div>
  </div>
  <script src="https://app.example.com/entry-notice.js" defer></script>
  ```
- **Notes for a new client:**
  - A separate client app can either use this fragment (and host its own `entry-notice.js` at `{ClientUrl}/entry-notice.js`) or render the overlay itself from `GET /Settings/public` → `entryNotice`. To skip it for returning visitors, set `entry_notice_ack={version}` yourself. The ack is **not stored server-side**. It is a client-set cookie, so it is purely advisory.
  - The script URL is built from the **first** entry of the `ClientUrl` config. A second client origin on the same API would still load the first origin's script.
  - Language fallback here differs from LanguagePolicy: an unsupported `lang` falls through to `Accept-Language`, not straight to the default.
