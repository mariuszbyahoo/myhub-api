# Pages (public Section Engine pages)

- **Controller:** `PagesController` — `MyHub.VideoHosting.API/Controllers/PagesController.cs`
- **Route prefix:** `/pages` (`PagesController.cs:22`)
- **Class-level attributes:** `[ApiController]` (`:21`). There is no `[Authorize]` and no `[AllowAnonymous]`, and there is no global fallback policy (`Program.cs:505-506`), so **every action is anonymous**.
- Admin authoring (draft, publish, meta, delete) is in [AdminPages.md](AdminPages.md).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/pages` | anonymous | Server-rendered HTML of the home page |
| GET | `/pages/{slug}` | anonymous | Server-rendered HTML of a published page |
| GET | `/pages/nav` | anonymous | JSON: auto-generated left-nav entries |
| GET | `/pages/{slug}/doc` | anonymous | JSON: published page document (for client-side rendering) |

## Caching model (all four endpoints)
- **Server output cache:** every action carries `[OutputCache(PolicyName = "MarketingPage")]` (`PagesController.cs:43,52,64,79`). The policy expires after **5 min**, varies by the `slug` route value, and varies by the entry-notice key (`Program.cs:518-523`; `EntryNoticeRenderer.CacheVaryKey`, `MyHub.VideoHosting.API/Helpers/EntryNoticeRenderer.cs:109-116`). Entries are tagged `page:{slug}` (HTML and `/doc`) or `pages:nav` (nav). Admin publish, meta edits and deletes evict those tags (`AdminPagesController.cs:133,136,146,149,159,162`).
- **In-memory cache:** `PageService` caches published pages process-wide with no expiry, invalidated on publish, meta update and delete (`MyHub.VideoHosting.Services/PageService.cs:40-67`). Misses are not cached.
- **HTTP headers:** `Cache-Control: public, max-age=300, s-maxage=300` on HTML, `/doc` and nav (`PagesController.cs:68,87,103`). For HTML pages only, while the entry notice is **enabled**, this is replaced with `Cache-Control: private, no-store` plus `Vary: Cookie`, and the overlay HTML is embedded (`PagesController.cs:110-116`). `/doc` and `/nav` keep the public header even when the notice is on. They contain no notice.
- Framework behaviour (not repo code): ASP.NET Core's default output-cache policy, which `AddPolicy` builds on, only stores `200` responses to unauthenticated GET/HEAD requests. **[UNVERIFIED]**: not checked against the exact framework version in use.

## Page document schema (used by `/pages/{slug}/doc` and the admin draft endpoints)
Serialized with `SectionJson.Options` (`MyHub.VideoHosting.DTOs/Sections/SectionJson.cs:17-26`): web defaults (camelCase), **all enums as strings** (a global `JsonStringEnumConverter` in these options), and `AllowOutOfOrderMetadataProperties`. It is serialized by hand with `JsonSerializer.Serialize`, not through MVC.

**`PublishedPage`** (`MyHub.VideoHosting.DTOs/Pages/PublishedPage.cs:12`):

| Field | Type | Nullable | Notes |
|---|---|---|---|
| `slug` | string | no | `:14` |
| `isHome` | bool | no | `:15` |
| `title` | string | no | `:16` |
| `metaDescription` | string | yes | `:17` |
| `ogImageKey` | string | yes | `:18` |
| `sections` | array of `Section` | no | Polymorphic, with a `"type"` discriminator (`:19`). |
| `renderMode` | string enum `PageRenderMode` | no | `"InAppCsr"` (0, default) or `"MarketingSsr"` (1) (`:23`; enum `MyHub.VideoHosting.DTOs/Pages/PageRenderMode.cs:14-18`). Stored, but rendering does not consume it yet (`PageRenderMode.cs:3-6`). |
| `showInNav` | bool | no | `:24` |
| `navOrder` | int | no | `:25` |
| `navCategory` | string | yes | `:26` |
| `cleanUrl` | string | yes | Display-only. Not editable through the API (`:21-22,27`). |

**`Section`**: abstract, with discriminator property `"type"` (`MyHub.VideoHosting.DTOs/Sections/Section.cs:15-27`). The `"type"` values and their fields (all in `MyHub.VideoHosting.DTOs/Sections/`):

| `type` | Class (file:line) | Fields |
|---|---|---|
| `hero` | `HeroSection` (`HeroSection.cs:7`) | `heading` string; `subheading` string?; `backgroundImageKey` string? (R2 key or absolute URL); `cta` `Cta`? |
| `richText` | `RichTextSection` (`RichTextSection.cs:8`) | `heading` string?; `body` string (plain text; the SSR renderer HTML-encodes it and splits paragraphs on blank lines — `RichTextSection.cs:3-7`) |
| `ctaBanner` | `CtaBannerSection` (`CtaBannerSection.cs:8`) | `heading` string?; `subheading` string?; `cta` `Cta` |
| `featureGrid` | `FeatureGridSection` (`FeatureGridSection.cs:7`) | `heading` string?; `items` `[{ icon: string?, title: string, body: string }]` (`:13-17`) |
| `pricing` | `PricingSection` (`PricingSection.cs:7`) | `heading` string?; `tiers` `[{ name: string, price: string, period: string?, features: string[], cta: Cta? }]` (`:13-19`). Prices are free text, not linked to Stripe products. |
| `testimonials` | `TestimonialsSection` (`TestimonialsSection.cs:6`) | `heading` string?; `items` `[{ quote, author: string, role: string? }]` (`:12-16`) |
| `faq` | `FaqSection` (`FaqSection.cs:6`) | `heading` string?; `items` `[{ question, answer: string }]` (`:12-15`) |
| `footer` | `FooterSection` (`FooterSection.cs:6`) | `columns` `[{ title: string?, links: [{ label, url: string }] }]`; `copyright` string? (`:8-21`) |
| `logoStrip` | `LogoStripSection` (`LogoStripSection.cs:7`) | `heading` string?; `logos` `[{ imageUrl: string, alt: string?, url: string? }]` (`:13-17`) |
| `gallery` | `GallerySection` (`GallerySection.cs:7`) | `heading` string?; `images` `[{ imageUrl: string, caption: string? }]` (`:13-16`) |
| `videoShowcase` | `VideoShowcaseSection` (`VideoShowcaseSection.cs:14`) | `heading` string?; `filmIds` GUID[] (ordered). There is no playback URL in the document; a client resolves films and playback itself (`:6-13`). |

**`Cta`** (`MyHub.VideoHosting.DTOs/Sections/Cta.cs:10-16`): `label` string; `mode` string enum `CtaMode`; `target` string? (URL for ExternalUrl/BookCall); `sectionAnchor` string? (element id for ScrollToSection).
**`CtaMode`** (`MyHub.VideoHosting.DTOs/Sections/CtaMode.cs:10-17`, implicit values): `Subscribe` (0), `Register` (1), `BookCall` (2), `ExternalUrl` (3), `ScrollToSection` (4). In `/doc` JSON the CTA is **not resolved**: the client must map `Subscribe`/`Register` to its own routes. The SSR HTML resolves them through `CtaLinkResolver`: Register → `{SpaBaseUrl}/account/register`, Subscribe → `{ClientUrl}/subscribe`, which degrades to Register when `PaymentMode=None` (`Program.cs:260-273`).

---

### `GET /pages`
- **Source:** `MyHub.VideoHosting.API/Controllers/PagesController.cs:44`
- **Auth:** anonymous.
- **Response:** `200 text/html; charset=utf-8`, the home page (`IsHome = true`) rendered server-side by `SectionRenderer` (`PagesController.cs:92-120`). The entry-notice overlay is embedded when enabled.
- **Status codes:** `200`; `404` ProblemDetails (JSON) when there is no home page or it is unpublished (`:94`); `500` (e.g. the marketing Razor view is missing — `MyHub.VideoHosting.API/Helpers/SectionRenderer.cs:73`).
- **Caching:** see the caching model above. The output-cache tag is `page:{homeSlug}` (`:47,98`).
- **Example:** `GET /pages` returns `200` with `<!DOCTYPE html>…`

### `GET /pages/{slug}`
- **Source:** `MyHub.VideoHosting.API/Controllers/PagesController.cs:53`
- **Auth:** anonymous.
- **Route params:** `slug` string. Valid slugs are `^[a-z0-9_-]+$` (`MyHub.VideoHosting.DTOs/Pages/SlugRules.cs:17`).
- **Response:** `200 text/html`, the published document only. Drafts never leak (`PageService.cs:211-213`).
- **Status codes:** `200`; `404` ProblemDetails for an unknown or never-published slug; `500`.
- **Caching:** see above.
- **Example:** `GET /pages/showcase` returns `200` with HTML.

### `GET /pages/nav`
- **Source:** `MyHub.VideoHosting.API/Controllers/PagesController.cs:65`
- **Auth:** anonymous.
- **Response:** `200`, a JSON array of `PageNavItem` (`MyHub.VideoHosting.DTOs/Pages/PageNavItem.cs:8`), serialized by MVC (camelCase, no enums):

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `slug` | string | no | `:10` |
  | `title` | string | no | `:11` |
  | `navCategory` | string | yes | Carried for later grouping (`:5-6,12`). |
  | `navOrder` | int | no | `:13` |

  Selection: published (`PublishedAt != null`), `RenderMode = InAppCsr` and `ShowInNav = true`. Ordered by `navOrder`, then `title` (`PageService.cs:71-86`). Not cached in memory: it hits the DB on every output-cache miss.
- **Status codes:** `200`; `500`.
- **Caching:** output cache tagged `pages:nav` (`PagesController.cs:67`), plus `Cache-Control: public, max-age=300, s-maxage=300` (`:68`).
- **Example:**
  ```json
  [ { "slug": "faq", "title": "FAQ", "navCategory": null, "navOrder": 1 } ]
  ```

### `GET /pages/{slug}/doc`
- **Source:** `MyHub.VideoHosting.API/Controllers/PagesController.cs:80`
- **Auth:** anonymous.
- **Route params:** `slug` string.
- **Response:** `200 application/json`, `PublishedPage` (schema above).
- **Status codes:** `200`; `404` ProblemDetails when the slug is unknown or unpublished (`:83`); `500`.
- **Caching:** tagged `page:{slug}` (`:86`), plus `Cache-Control: public, max-age=300, s-maxage=300` (`:87`).
- **Example:**
  ```json
  {
    "slug": "faq", "isHome": false, "title": "FAQ", "metaDescription": "Answers", "ogImageKey": null,
    "sections": [
      { "type": "hero", "heading": "Questions?", "subheading": null, "backgroundImageKey": null,
        "cta": { "label": "Join", "mode": "Register", "target": null, "sectionAnchor": null } },
      { "type": "faq", "heading": null, "items": [ { "question": "Is it free?", "answer": "Partly." } ] }
    ],
    "renderMode": "InAppCsr", "showInNav": true, "navOrder": 1, "navCategory": null, "cleanUrl": null
  }
  ```

## Notes / quirks
- A page with slug `nav` cannot be fetched as HTML at `/pages/nav`, because the literal route wins and returns the nav JSON (`PagesController.cs:59-62`). Its `/pages/nav/doc` still works.
- Slug case: the in-memory cache key is lower-cased, but the DB lookup is case-sensitive (`PageService.cs:43,46`). So `/pages/FAQ` returns 200 only if `/pages/faq` was cached first, and 404 otherwise.
- Page titles and section text are **single-language** strings. There is no per-language variant of pages in the current DTOs.
- The 404 from these endpoints is a JSON ProblemDetails, even for the HTML routes (`[ApiController]` `NotFound()`).
