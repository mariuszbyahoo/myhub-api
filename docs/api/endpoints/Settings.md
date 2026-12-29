# Settings (per-instance settings singleton)

- **Controller:** `SettingsController` — `MyHub.VideoHosting.API/Controllers/SettingsController.cs`
- **Route prefix:** `/Settings` (`[Route("[controller]")]`, `SettingsController.cs:20`). Routing is case-insensitive.
- **Class-level attributes:** `[ApiController]` (`:21`), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]` (`:22`). The policy `"Admin"` requires role `"admin"` (`Program.cs:505-506`; `MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:12,17`). The JWT comes from the `stac` cookie, or the `Authorization: Bearer` header when no `stac` cookie is present (`Program.cs:462-470`).
- **Method-level override:** `GET /Settings/public` is `[AllowAnonymous]` (`:50`).
- **Storage and caching:** a single jsonb row `MyHubSettings.Data` at the fixed id `5e771465-0000-4000-8000-000000000001` (`MyHub.VideoHosting.DAL/DAOs/MyHubSettings.cs:15,20`). It is read through `SettingsService`, which caches the deserialized model in the process-wide `IMemoryCache` under key `"myhub-settings"` **with no expiry**, and removes it on `Update` (`MyHub.VideoHosting.Services/SettingsService.cs:25,33-42,58`). A direct DB edit is therefore not seen until the process restarts.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/Settings` | Admin policy (JwtBearer) | Full settings model |
| GET | `/Settings/public` | anonymous | Hand-picked public projection; see [../public-config.md](../public-config.md) |
| PUT | `/Settings` | Admin policy (JwtBearer) | Replace the whole settings model |

## `MyHubSettingsModel` (`MyHub.VideoHosting.DTOs/Settings/MyHubSettingsModel.cs:12`)
This is the response of `GET /Settings` and `PUT /Settings`, and the body of `PUT /Settings`. MVC serializes it with web defaults. The enums carry type-level string converters, so they are **names** on the wire (and integers are still accepted on input).

| Field | Type | Nullable | Default | Notes |
|---|---|---|---|---|
| `calendlyEnabled` | bool | no | `false` | `:15` |
| `commentsEnabled` | bool | no | `true` | Global comments switch (`:23`). Also public via `GET /api/comments/settings` (`MyHub.VideoHosting.API/Controllers/CommentsController.cs:94-97`). |
| `showcaseSeededV1` | bool | no | `false` | Internal seed guard (`:27`). |
| `aboutSeededV1` | bool | no | `false` | Internal seed guard (`:31`). |
| `coolingOffMode` | string enum `CoolingOffMode` | no | `"None"` | `DelayedAccess` (0), `ImmediateWithWaiver` (1), `None` (2) (`:41`; enum `MyHub.VideoHosting.DTOs/Settings/CoolingOffMode.cs:36-59`). |
| `coolingOffDays` | int | no | `14` | Stored raw; values `<= 0` are normalised to 14 where used (`:50`). |
| `coolingOffSeededV1` | bool | no | `false` | Internal seed guard (`:55`). |
| `instanceSeedVersion` | int | no | `0` | Last applied instance seed-file version (`:62`). |
| `webAnalyticsMode` | string enum `WebAnalyticsMode` | no | `"None"` | `None` (0), `Umami` (1) (`:72`; enum `MyHub.VideoHosting.DTOs/Settings/WebAnalyticsMode.cs:27-44`). |
| `webAnalyticsHost` | string | yes | `null` | Bare hostname (`:76`). |
| `webAnalyticsWebsiteId` | string | yes | `null` | Hyphenated UUID (`:79`). |
| `webAnalyticsRequiresConsent` | bool | yes | `null` | `null` = provider default (`:87`). |
| `supportedLanguages` | string[] | no | `["en","pl"]` | Lowercase ISO 639-1 (`:105`). |
| `defaultLanguage` | string | no | `"en"` | Must be in `supportedLanguages` (`:117`). |
| `branding` | `BrandingModel` | no | defaults | See [../public-config.md](../public-config.md#branding) (`:125`). |
| `entryNotice` | `EntryNoticeModel` | no | disabled | See [../public-config.md](../public-config.md#entrynotice) (`:133`). |

---

### `GET /Settings`
- **Source:** `MyHub.VideoHosting.API/Controllers/SettingsController.cs:41`
- **Auth:** Admin policy (JwtBearer).
- **Response:** `200` `MyHubSettingsModel` (above). It is the cached instance as stored: **unfiltered**, with no `BrandingPolicy.ForPublic`/`EntryNoticePolicy.ForPublic` applied, and internal seed guards included.
- **Status codes:** `200`; `401` (empty body, `WWW-Authenticate: Bearer`); `403` (empty); `500`.
- **Caching:** no HTTP caching header. Server-side in-memory cache as described above.
- **Example:**
  ```json
  {
    "calendlyEnabled": false, "commentsEnabled": true, "showcaseSeededV1": true, "aboutSeededV1": true,
    "coolingOffMode": "None", "coolingOffDays": 14, "coolingOffSeededV1": true, "instanceSeedVersion": 2,
    "webAnalyticsMode": "Umami", "webAnalyticsHost": "stats.example.com", "webAnalyticsWebsiteId": "0d6c2f7e-1b2a-4c3d-8e9f-001122334455", "webAnalyticsRequiresConsent": null,
    "supportedLanguages": ["en","pl"], "defaultLanguage": "en",
    "branding": { "siteName": "Example Films", "logoUrl": "/branding/logo.svg", "faviconUrl": null, "ogImageUrl": null, "heroImageUrl": null, "themePreset": "MyHub", "tokenOverrides": { "--c-gold": "#7c3aed" }, "layout": { "nav": "Sidebar", "library": "Grid", "hero": "Full", "density": "Comfortable" }, "footer": null, "stringOverrides": null },
    "entryNotice": { "enabled": false, "title": {}, "body": {}, "acknowledgeLabel": {}, "declineLabel": null, "declineRedirectUrl": null, "version": 1 }
  }
  ```

### `GET /Settings/public`
- **Source:** `MyHub.VideoHosting.API/Controllers/SettingsController.cs:51`
- **Auth:** anonymous (`[AllowAnonymous]`, `:50`, overrides the class policy).
- **Response:** `200` `PublicConfigModel`. **Fully documented in [../public-config.md](../public-config.md).**
- **Status codes:** `200`; `500` (DB error on a cold cache).
- **Caching:** None set in code (no HTTP header). The server-side settings cache applies.
- **Example:** see public-config.md.

### `PUT /Settings`
- **Source:** `MyHub.VideoHosting.API/Controllers/SettingsController.cs:88`
- **Auth:** Admin policy (JwtBearer).
- **Body:** a full `MyHubSettingsModel`. This is a **wholesale replace**: anything omitted takes its C# default (`MyHub.VideoHosting.Services/SettingsService.cs:44-58`). Always do GET → modify → PUT.
- **Validation:** in order, with the first failure winning. Nothing is written on failure (`SettingsController.cs:91-97`). Each failure is a `400` JSON `{"code":"…"}`:

  | Code | Rule | Source |
  |---|---|---|
  | `web-analytics-host-invalid` | Mode `Umami` and the host is not a bare hostname (no scheme, port, path or whitespace) | `MyHub.VideoHosting.DTOs/Settings/WebAnalyticsPolicy.cs:17,44-57` |
  | `web-analytics-websiteid-invalid` | Mode `Umami` and the website id is not a hyphenated GUID | `WebAnalyticsPolicy.cs:20,51,64-65` |
  | `supported-languages-required` | Empty `supportedLanguages` | `MyHub.VideoHosting.DTOs/Localization/LanguagePolicy.cs:20,54` |
  | `language-code-invalid` | An entry or the default is not `^[a-z]{2}$`, or there are duplicates | `LanguagePolicy.cs:23,55-60` |
  | `default-language-not-supported` | `defaultLanguage` is not in the list | `LanguagePolicy.cs:26,63` |
  | `branding-unknown-token` | A `tokenOverrides` key is not one of the canonical `--c-*` tokens | `MyHub.VideoHosting.DTOs/Settings/BrandingPolicy.cs:29,48-60,114` |
  | `branding-token-invalid` | A token value contains `url(`, is over 64 chars, has control chars or `; { } < > \`, or does not match the colour/length/font-stack shapes | `BrandingPolicy.cs:26,136-144` |
  | `branding-asset-url-invalid` | `logoUrl`/`faviconUrl`/`ogImageUrl`/`heroImageUrl` is not a rooted relative path and not `https://` on the **same host and port as `Storage:R2:PublicBaseUrl`**. With no R2 base configured, only relative paths pass | `BrandingPolicy.cs:33,151-165` |
  | `branding-default-language-invalid` | `branding.defaultLanguage` is set and is not a two-letter code | `BrandingPolicy.cs` |
  | `branding-footer-cta-invalid` | `branding.footer.cta` is set and its `text` is blank or over 80 chars, or its `url` is not an absolute `http(s)` URL | `BrandingPolicy.cs` |
  | `entrynotice-body-invalid` | Body text over 20000 chars, with control chars, or containing markup (`<` followed by a letter, `!`, `/` or `?`) | `MyHub.VideoHosting.DTOs/Settings/EntryNoticePolicy.cs:27,86-92` |
  | `entrynotice-redirect-invalid` | `declineRedirectUrl` is not `https://` and not a rooted relative path | `EntryNoticePolicy.cs:31,99-109` |
  | `entrynotice-translation-incomplete` | Notice **enabled** and title, body, acknowledge label (and decline label, if set) do not have text for every supported language | `EntryNoticePolicy.cs:35,73-76,115-122` |

  In addition, `[ApiController]` model validation runs first. It returns a `400` **ValidationProblemDetails** for malformed JSON, an unknown enum name, or an explicit `null` or blank value in a non-nullable reference property: `supportedLanguages`, `defaultLanguage`, `branding`, `branding.themePreset`, `branding.tokenOverrides`, `branding.layout`, `entryNotice`, `entryNotice.title`/`body`/`acknowledgeLabel`. These are implicitly `[Required]` because the DTOs project enables nullable reference types (`MyHub.VideoHosting.DTOs/MyHub.VideoHosting.DTOs.csproj:9`). So `"defaultLanguage": ""` gives a ProblemDetails, not `language-code-invalid`. The `BadRequest("A settings body is required.")` at `:90` is effectively unreachable.
- **Response:** `200` with the persisted `MyHubSettingsModel` (re-read from the DB after cache invalidation, `:98-99`).
- **Status codes:** `200`; `400` `{code}` or ValidationProblemDetails; `401`/`403`; `500`.
- **Caching:** None set in code. It invalidates the server-side settings cache.
- **Example:**
  ```http
  PUT /Settings HTTP/1.1
  Content-Type: application/json
  Cookie: stac=<jwt>

  { …the full object from GET /Settings with "webAnalyticsMode": "Umami" changed… }
  ```
  Returns `200` with the stored model. On a bad host: `400 {"code":"web-analytics-host-invalid"}`.

## Quirks / risks
- **Omitting internal guards in a PUT resets them.** `showcaseSeededV1`, `aboutSeededV1`, `coolingOffSeededV1` and `instanceSeedVersion` are part of the PUT body. If a client sends a model without them, they reset to `false`/`0`. On the next startup:
  - the `showcase` and `about` engine pages are re-seeded, which re-publishes and overwrites editor edits (`MyHub.VideoHosting.DAL.Config/DALExtensions.cs:231-248,266-278`);
  - the instance seed file, if configured, re-applies and overwrites admin edits to branding and the entry notice (`MyHub.VideoHosting.DAL/Seed/InstanceSettingsSeeder.cs:105-112`).
- `SettingsService.Get()` hands out the **cached instance by reference**. Callers that mutate it before `Update` (for example the cooling-off seed, `DALExtensions.cs:296-301`, and `CommentsController.cs:106-107`) change the in-memory settings even if the write then fails.
- `PaymentMode` is **not** a stored setting and cannot be changed through this API. It is deploy configuration (see [../public-config.md](../public-config.md#paymentmode)).
