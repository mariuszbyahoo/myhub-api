# Public instance configuration (`GET /Settings/public`)

This page is for a client app that needs instance configuration **before login**: branding, the entry notice, analytics, the payments on/off switch and cooling-off copy. Every claim cites the working tree.

## The endpoint
- **Route:** `GET /Settings/public`, action `SettingsController.GetPublicConfig` (`MyHub.VideoHosting.API/Controllers/SettingsController.cs:49-84`).
- **Auth:** anonymous. `[AllowAnonymous]` (`SettingsController.cs:50`) overrides the class-level JwtBearer + Admin policy (`SettingsController.cs:22`).
- **Response type:** `PublicConfigModel` (`MyHub.VideoHosting.DTOs/Settings/PublicConfigModel.cs:9`), built by hand from the settings model (`SettingsController.cs:53-83`). It is an allow-list: a setting is public only if it is copied here.
- **Serialization:** MVC with web defaults (`Program.cs:500`), so property names are camelCase. Dictionary **keys are not re-cased** (no `DictionaryKeyPolicy`), so `"--c-gold"` and `"en"` arrive as stored.
- **Status codes:** `200`. `500` only if the settings row cannot be read on a cold cache.
- **Other public config endpoint:** the global comments flag is **not** in this projection. It has its own anonymous endpoint, `GET /api/comments/settings` → `{"commentsEnabled": bool}` (`MyHub.VideoHosting.API/Controllers/CommentsController.cs:94-97`).

## Caching
- **HTTP:** no `Cache-Control` or other caching header is set on this endpoint (`SettingsController.cs:49-84`). No `[OutputCache]` or `[ResponseCache]`.
- **Server:** every stored value comes from `SettingsService.Get()`, which caches the deserialized `MyHubSettingsModel` in the process-wide `IMemoryCache` under key `"myhub-settings"` with **no expiry** (`MyHub.VideoHosting.Services/SettingsService.cs:25,33-42`; registration `Program.cs:250-251`). The cache entry is removed only by `SettingsService.Update` (`SettingsService.cs:58`), i.e. `PUT /Settings`, the comments toggle, and the startup seeds. **A direct SQL edit of the row is not visible until the process restarts.**
- `paymentsEnabled` is computed per request from the scoped payment provider, which is fixed at startup by configuration (see [PaymentMode](#paymentmode)).

## Where values come from

| Origin | Fields |
|---|---|
| **DB**: the `MyHubSettings` singleton row, jsonb column `Data`, fixed id `5e771465-0000-4000-8000-000000000001` (`MyHub.VideoHosting.DAL/DAOs/MyHubSettings.cs:15,20`), deserialized with `SettingsJson.Options` (web defaults + string enums, `MyHub.VideoHosting.DTOs/Settings/MyHubSettingsModel.cs:138-153`). A missing row or missing key falls back to the C# defaults (`SettingsService.cs:37-41`). Written by `PUT /Settings` and by the startup seeds. | `coolingOffMode`, `coolingOffDays`, `withdrawalAllowed` (derived), `webAnalytics.*`, `branding.*`, `entryNotice.*` |
| **Configuration** (appsettings / env): key `PaymentMode` | `paymentsEnabled` |
| **Code constant** | `waiverVersion` (`CoolingOffPolicy.CurrentWaiverVersion = "v1"`, `MyHub.VideoHosting.Contracts/Payments/CoolingOffPolicy.cs:21`) |
| **Configuration**: key `Storage:R2:PublicBaseUrl` (`MyHub.VideoHosting.Infrastructure/Storage/R2Options.cs:9,28`) | not a field itself, but it filters the `branding.*Url` fields (an asset is dropped unless it is relative or on this host) |

---

## Field reference

### Top level — `PublicConfigModel`

| Field | Type | Nullable | Wire format | Default (fresh instance) | Source | Notes |
|---|---|---|---|---|---|---|
| `coolingOffMode` | string | no | **string** (projected with `.ToString()`, `SettingsController.cs:56`) | `"None"` (`MyHubSettingsModel.cs:41`) | `PublicConfigModel.cs:13` | One of `"DelayedAccess"`, `"ImmediateWithWaiver"`, `"None"`. See [CoolingOffMode](#cooloffmode-enum). |
| `coolingOffDays` | int | no | number | `14` | `PublicConfigModel.cs:16`; projection `SettingsController.cs:58` | **Normalised**: a stored value `<= 0` is served as 14 (`CoolingOffPolicy.NormalizeDays`, `CoolingOffPolicy.cs:81-82`). |
| `withdrawalAllowed` | bool | no | bool | `false` | `PublicConfigModel.cs:30`; `SettingsController.cs:61` | `coolingOffMode != None` (`CoolingOffPolicy.cs:95`). An **offer-time** hint for purchase copy only. It is not a per-purchase permission. Owned items use `canWithdraw` on `GET /Entitlements/mine` (`PublicConfigModel.cs:18-29`). |
| `waiverVersion` | string | yes (type), never null in practice | string | `"v1"` | `PublicConfigModel.cs:34`; `SettingsController.cs:62` | Code constant. Send it back in checkout metadata when the buyer waives (`CoolingOffPolicy.cs:17-31`). |
| `paymentsEnabled` | bool | no | bool | `false` (when `PaymentMode` is unset) | `PublicConfigModel.cs:42`; `SettingsController.cs:65` | `ICheckoutService.PaymentsEnabled` → `IPaymentProvider.IsEnabled` (`MyHub.VideoHosting.Infrastructure/Stripe/CheckoutService.cs:29`). `false` for `NullPaymentProvider` (`MyHub.VideoHosting.Infrastructure/Payments/NullPaymentProvider.cs:24`), `true` for both Stripe providers (`MyHub.VideoHosting.Infrastructure/Payments/StripePaymentProviderBase.cs:53`). The mode **name** is deliberately not exposed (`SettingsController.cs:63-64`). |
| `webAnalytics` | object | no | — | see below | `PublicConfigModel.cs:49`; `SettingsController.cs:66-75` | [WebAnalytics](#webanalytics) |
| `branding` | object | no | — | see below | `PublicConfigModel.cs:58`; `SettingsController.cs:79` | [Branding](#branding) |
| `entryNotice` | object | no | — | see below | `PublicConfigModel.cs:65`; `SettingsController.cs:82` | [EntryNotice](#entrynotice) |

### CoolingOffMode enum
`MyHub.VideoHosting.DTOs/Settings/CoolingOffMode.cs:36-59`. It has a type-level `JsonStringEnumConverter<CoolingOffMode>` (KAN-43, `:11-19,36`), so `GET /Settings` also emits names. In the public model the field is a plain `string`.

| Name | Value | Meaning |
|---|---|---|
| `DelayedAccess` | 0 | Purchase recorded now; access unlocks after `coolingOffDays`, unless the buyer waives (`:39-44`; `CoolingOffPolicy.cs:65-68`). |
| `ImmediateWithWaiver` | 1 | Access immediately; the buyer must consent and waive; evidence is recorded (`:46-51`). |
| `None` | 2 | **Default.** No cooling-off; no withdraw UI (`:53-58`). |

### WebAnalytics
`WebAnalyticsPublicModel` (`MyHub.VideoHosting.DTOs/Settings/PublicConfigModel.cs:72-95`), projected at `SettingsController.cs:66-75`.

| Field | Type | Nullable | Wire format | Default | DB source field | Notes |
|---|---|---|---|---|---|---|
| `mode` | string | no | **string** (`.ToString()`, `SettingsController.cs:69`) | `"None"` | `webAnalyticsMode` (`MyHubSettingsModel.cs:72`) | `"None"` (0) or `"Umami"` (1). Enum at `MyHub.VideoHosting.DTOs/Settings/WebAnalyticsMode.cs:27-44`, with a type-level string converter. GA4 and Plausible are **not** members (`:22-24`). |
| `host` | string | yes | string | `null` | `webAnalyticsHost` (`MyHubSettingsModel.cs:76`) | Bare hostname, no scheme (validated on PUT: `WebAnalyticsPolicy.cs:30-32,56-57`). Passed through **even when `enabled` is false** (`SettingsController.cs:70`). |
| `websiteId` | string | yes | string | `null` | `webAnalyticsWebsiteId` (`MyHubSettingsModel.cs:79`) | Hyphenated UUID. Passed through regardless of `enabled`. |
| `requiresConsent` | bool | **yes** (tri-state) | bool or null | `null` | `webAnalyticsRequiresConsent` (`MyHubSettingsModel.cs:87`) | `null` = the client resolves the provider default (`PublicConfigModel.cs:84-87`). |
| `enabled` | bool | no | bool | `false` | computed | `mode == Umami && host non-blank && websiteId non-blank` (`MyHub.VideoHosting.DTOs/Settings/WebAnalyticsPolicy.cs:78-82`). **Gate on this alone.** Nothing server-side injects a beacon (`MyHubSettingsModel.cs:64-71`). |

### Branding
`BrandingModel` (`MyHub.VideoHosting.DTOs/Settings/BrandingModel.cs:22-57`), passed through `BrandingPolicy.ForPublic(settings.Branding, Storage:R2:PublicBaseUrl)` (`SettingsController.cs:79`; `MyHub.VideoHosting.DTOs/Settings/BrandingPolicy.cs:174-195`). `ForPublic` **drops** anything that would fail write validation instead of erroring.

| Field | Type | Nullable | Default | Source | Public filtering |
|---|---|---|---|---|---|
| `siteName` | string | yes | `null` (= use the preset's own name) | `BrandingModel.cs:25` | None. Passed verbatim (`BrandingPolicy.cs:181`). Treat it as text. |
| `logoUrl` | string | yes | `null` | `BrandingModel.cs:28` | `null` unless it is a rooted relative path (`^/(?![/\\])[A-Za-z0-9\-._~/%?=&+]*$`) or `https://` on the **same host and port** as `Storage:R2:PublicBaseUrl`. Max 2048 chars. With no R2 base configured, only relative paths survive (`BrandingPolicy.cs:91-97,151-165,182`). |
| `faviconUrl` | string | yes | `null` | `BrandingModel.cs:31` | Same rule (`BrandingPolicy.cs:183`). |
| `ogImageUrl` | string | yes | `null` | `BrandingModel.cs:34` | Same rule (`BrandingPolicy.cs:184`). |
| `heroImageUrl` | string | yes | `null` | `BrandingModel.cs:37` | Same rule (`BrandingPolicy.cs:185`). |
| `themePreset` | string | no | `"MyHub"` | `BrandingModel.cs:40,56` | A blank value is replaced with `"MyHub"` (`BrandingPolicy.cs:186-188`). It is a name in the **SPA's** preset registry, so the API does not validate it against any list. |
| `tokenOverrides` | object `{ "--c-…": string }` | no | `{}` | `BrandingModel.cs:47` | Only canonical keys whose values pass the shape check survive (`BrandingPolicy.cs:189-191`). Allowed keys (`BrandingPolicy.cs:48-60`): `--c-primary`, `--c-gold`, `--c-error`, `--c-warning`, `--c-success`, `--c-info`, `--c-surface-0`, `--c-surface-1`, `--c-surface-2`, `--c-border`, `--c-border-2`, `--c-text`, `--c-text-1`, `--c-text-2`, `--c-text-3`, `--c-on-gold`, `--c-on-gold-label`, `--c-on-error`, `--c-on-success`, `--c-on-primary`. Allowed values: `#rgb`/`#rrggbb`/`#rrggbbaa`, `rgb[a]()`/`hsl[a]()`/`oklch()` with numeric args, a CSS length (`px rem em % vh vw vmin vmax ch ex pt`) or `0`, or a font stack of up to 6 families. Max 64 chars. Never `url(`, never `; { } < > \` (`BrandingPolicy.cs:62-86,136-144`). Fonts are therefore expressed as token **values**; there is no font-file upload field. |
| `layout` | object `LayoutModel` | no | all defaults | `BrandingModel.cs:50`; class `:60-66` | `null` is replaced with defaults (`BrandingPolicy.cs:192`). |
| `layout.nav` | **string** enum `NavVariant` | no | `"Sidebar"` | `BrandingModel.cs:62` | `Sidebar` (0), `Topbar` (1) (`:73-79`). |
| `layout.library` | **string** enum `LibraryVariant` | no | `"Grid"` | `BrandingModel.cs:63` | `Grid` (0), `List` (1), `Masonry` (2) (`:82-89`). |
| `layout.hero` | **string** enum `HeroVariant` | no | `"Full"` | `BrandingModel.cs:64` | `Full` (0), `Compact` (1), `None` (2) (`:92-99`). |
| `layout.density` | **string** enum `Density` | no | `"Comfortable"` | `BrandingModel.cs:65` | `Comfortable` (0), `Compact` (1) (`:102-108`). |
| `layout.showCourses` | bool | no | `true` | `BrandingModel.cs`, class `LayoutModel` | `false` = the SPA hides the course catalogue: no nav entry, `/collections` and `/collections/:id` redirect to `/library`. Presentation only; `GET /Collections` stays public. |
| `stringOverrides` | object `{ i18nKey: string }` | yes | `null` | `BrandingModel.cs:53` | **No validation on write or read** (`BrandingPolicy.cs:105-124,193`). Render as text, never as HTML. |

All four layout enums carry type-level `JsonStringEnumConverter<T>` attributes (`BrandingModel.cs:68-73,82,92,102`), so they are **names** on the wire, as the KAN-43 "settings-enum-wire-format" lesson requires (bare `AddControllers()` would otherwise emit ordinals).

### EntryNotice
`EntryNoticeModel` (`MyHub.VideoHosting.DTOs/Settings/EntryNoticeModel.cs:22-49`), projected through `EntryNoticePolicy.ForPublic` (`SettingsController.cs:82`; `MyHub.VideoHosting.DTOs/Settings/EntryNoticePolicy.cs:131-152`).

This is the only "entry / welcome / gate" screen in the codebase. It is explicitly **not age verification** (`EntryNoticeModel.cs:10-14`): it is a self-acknowledged notice (disclaimer or content warning). There is no age-gate, date-of-birth or separate welcome-screen setting anywhere in the settings model (`MyHubSettingsModel.cs:12-134`).

| Field | Type | Nullable | Default | Source | Notes |
|---|---|---|---|---|---|
| `enabled` | bool | no | `false` | `EntryNoticeModel.cs:25` | |
| `title` | object `{lang: string}` | no | `{}` | `:28` | **Disabled notice → always `{}`.** The draft text is never served (`EntryNoticePolicy.cs:133-134`). |
| `body` | object `{lang: string}` | no | `{}` | `:32` | Plain text; paragraphs are separated by blank lines. A language whose body fails validation (markup, control chars, over 20000) is **dropped** (`EntryNoticePolicy.cs:136-140`). Render as text nodes. |
| `acknowledgeLabel` | object `{lang: string}` | no | `{}` | `:35` | |
| `declineLabel` | object `{lang: string}` | **yes** | `null` | `:38` | `null` or empty = no decline button. |
| `declineRedirectUrl` | string | yes | `null` | `:44` | Only `https://…` (no credentials) or a rooted relative path. Anything else is served as `null` (`EntryNoticePolicy.cs:99-109,149`). `null` means the client shows its own bare decline page. |
| `version` | int | no | `1` | `:48` | Always present, even when disabled (`EntryNoticePolicy.cs:134`). The ack cookie `entry_notice_ack` must equal this value (`MyHub.VideoHosting.API/Helpers/EntryNoticeRenderer.cs:50,122-125`). Bumping it re-prompts everyone. |

`{lang: string}` maps are `LocalizedText` (`MyHub.VideoHosting.DTOs/Localization/LocalizedText.cs:34`): keys are lowercase ISO 639-1 codes and lookups are case-insensitive server-side. A server-rendered HTML version of the same notice is at `GET /entry-notice/fragment` ([endpoints/EntryNotice.md](endpoints/EntryNotice.md)).

### Example
```json
{
  "coolingOffMode": "DelayedAccess",
  "coolingOffDays": 14,
  "withdrawalAllowed": true,
  "waiverVersion": "v1",
  "paymentsEnabled": true,
  "webAnalytics": { "mode": "Umami", "host": "stats.example.com", "websiteId": "0d6c2f7e-1b2a-4c3d-8e9f-001122334455", "requiresConsent": true, "enabled": true },
  "branding": {
    "siteName": "Example Films",
    "logoUrl": "https://media.example.com/branding/logo.svg",
    "faviconUrl": "/favicon.ico",
    "ogImageUrl": null,
    "heroImageUrl": null,
    "themePreset": "MyHub",
    "tokenOverrides": { "--c-gold": "#7c3aed", "--c-surface-0": "oklch(0.2 0.02 250)" },
    "layout": { "nav": "Topbar", "library": "Grid", "hero": "Compact", "density": "Comfortable" },
    "stringOverrides": { "nav.library": "Films" }
  },
  "entryNotice": {
    "enabled": true,
    "title": { "en": "Before you continue", "pl": "Zanim przejdziesz dalej" },
    "body": { "en": "This site contains mature themes.", "pl": "Strona zawiera treści dla dorosłych odbiorców." },
    "acknowledgeLabel": { "en": "Enter", "pl": "Wejdź" },
    "declineLabel": { "en": "Leave", "pl": "Wyjdź" },
    "declineRedirectUrl": "https://www.example.org/",
    "version": 2
  }
}
```

---

## PaymentMode
`MyHub.VideoHosting.Contracts/Payments/PaymentMode.cs:8-16`. It has no JSON converter, and it is **never serialized on any public endpoint**. Only the boolean `paymentsEnabled` is exposed.

| Name | Value | Meaning | Active provider |
|---|---|---|---|
| `None` | 0 | **Default.** Payments disabled, content-only deploy. No Stripe config needed (`PaymentMode.cs:10-11`). | `NullPaymentProvider` (`IsEnabled = false`). Every operation is a no-op. Checkout/product endpoints return 503 (`StripeCheckoutController.cs:57,142,188`; `StripeProductsController.cs:39`). |
| `Connect` | 1 | Stripe Connect marketplace: a per-creator connected account plus a platform application fee (`PaymentMode.cs:12-13`). | `StripeConnectPaymentProvider` |
| `Standalone` | 2 | The owner's own plain Stripe account; no Connect, no platform fee (`PaymentMode.cs:14-15`). | `StripeStandalonePaymentProvider` |

**Where it is read** (configuration only, **never the DB**):
1. `MyHub.VideoHosting.Infrastructure/ServiceCollectionExtension/ServiceCollectionExtension.cs:28-29`: `Enum.TryParse<PaymentMode>(configuration["PaymentMode"], ignoreCase: true, …)`, defaulting to `None` when the value is missing or unparsable. This selects the scoped `IPaymentProvider` (`:88`). When the mode is not `None`, startup **throws** if the Stripe secret key is missing (`:44-57`).
2. `Program.cs:268-270`: the same parse, separately, for the marketing `CtaLinkResolver`, where Subscribe CTAs degrade to Register when the mode is `None` (`Program.cs:260-273`; `MyHub.VideoHosting.API/Marketing/CtaLinkResolver.cs:41`).

Deploy wiring: env var `PaymentMode`, sourced from `PAYMENT_MODE` with default `None` (`deploy/docker-compose.yml:126-129`). Changing it requires a restart.

Quirk: `Enum.TryParse` also accepts numeric strings, including undefined ones. `PaymentMode=7` parses "successfully" to `(PaymentMode)7`, and `PaymentProviderResolver.Resolve` would then throw `NotSupportedException` when the provider is first resolved (`MyHub.VideoHosting.Infrastructure/Payments/PaymentProviderResolver.cs:22-26`). That breaks `GET /Settings/public` with a 500.

---

## NOT exposed publicly
These exist but are **not** in `GET /Settings/public`. Some are reachable elsewhere, as noted.

| Item | Where it lives | Public elsewhere? |
|---|---|---|
| `PaymentMode` name (None/Connect/Standalone) | config `PaymentMode` | No. Only `paymentsEnabled` (deliberate: `SettingsController.cs:63-64`; `PublicConfigModel.cs:36-41`). |
| `supportedLanguages`, `defaultLanguage` | DB (`MyHubSettingsModel.cs:105,117`) | **No.** A client must infer the languages from the keys of the `LocalizedText` maps, or read `GET /Settings` as an admin. |
| `commentsEnabled` | DB (`MyHubSettingsModel.cs:23`) | Yes: `GET /api/comments/settings` (anonymous, `CommentsController.cs:94-97`). |
| `calendlyEnabled` | DB (`MyHubSettingsModel.cs:15`) | No public endpoint found in the controllers reviewed. |
| `webAnalytics*` raw values | DB | Partly: the public projection carries them plus the computed `enabled`. |
| Raw (unfiltered) branding and entry-notice draft text | DB | No. The public view is filtered; a disabled notice's text is hidden. |
| Seed guards `showcaseSeededV1`, `aboutSeededV1`, `coolingOffSeededV1`, `instanceSeedVersion` | DB (`MyHubSettingsModel.cs:27,31,55,62`) | No. |
| `coolingOffDays` raw value | DB | Only normalised. |
| Payment fee (`NettApplicationFee`), Stripe keys, R2 config, `ClientUrl`, `ApiUrl` | config | No. `ClientUrl` leaks indirectly as the `entry-notice.js` script origin in `GET /entry-notice/fragment`. |

### Settings that do NOT exist at all (checked)
- **Age gate / age verification / welcome screen:** no such setting. The only pre-entry screen is the entry notice above, which is explicitly not age verification (`EntryNoticeModel.cs:10-14`). A search for `AgeGate|age verif|WelcomeScreen` across `*.cs`/`*.cshtml`/`*.json` found only the "not age verification" comments.
- **Instance-wide "free for registered users" tier flag:** does not exist as a setting. `FreeForRegistered` is a **per-video** boolean on `VideoMetadata` (`MyHub.VideoHosting.DAL/DAOs/VideoMetadata.cs:56`). It is set through the films access endpoint (`MyHub.VideoHosting.API/Controllers/FilmsAccessController.cs:35`; `MyHub.VideoHosting.DTOs/Films/AccessState.cs:41`), exposed on film tiles (`MyHub.VideoHosting.DTOs/Films/FilmTileDto.cs:24`), and enforced by `ContentAccessResolver.CanAccessVideoAsync(…, freeForRegistered)` (`MyHub.VideoHosting.Contracts/Services/IContentAccessResolver.cs:21`).
- **Registration on/off (disable self-registration):** no setting or config key. `POST /account/register` (`Auth/AccountApi/AccountRegistrationController.cs`) has no enable/disable check. It only refuses disposable-email domains (KAN-90) and always assigns role `NonSubscriber`.
- **Payments-enabled flag in the DB:** no. It is purely the `PaymentMode` configuration.

---

## Instance settings seed (KAN-140)
`MyHub.VideoHosting.DAL/Seed/InstanceSettingsSeeder.cs`, invoked at startup from `MyHub.VideoHosting.DAL.Config/DALExtensions.cs:310-323` (inside `MigrateAndPopulateDatabase`, called at `Program.cs:539`).

- **Config key:** `InstanceSeed:Path` (env `InstanceSeed__Path`) (`InstanceSettingsSeeder.cs:63-64`). The deploy sets `/app/instance/settings.seed.json` (`deploy/docker-compose.yml:177-182`).
- **File shape:** `InstanceSeedFile` (`InstanceSettingsSeeder.cs:16-26`): `{ "seedVersion": int >= 1, "branding": BrandingModel?, "entryNotice": EntryNoticeModel?, "seedMigrations": [{ "version": int, "branding": {...} }]? }`, parsed with `SettingsJson.Options` (camelCase, string enums) (`:95`). **Only branding and the entry notice** can be seeded. Languages, analytics and cooling-off cannot.
- **Semantics:** seed-once with a version bump. It applies only if `seedVersion` > the stored `instanceSeedVersion` (`:105-112`). A present slice **replaces** the stored slice wholesale, edits made in the admin panel included. Exception: when `seedMigrations` lists the file's own version, an instance that is already seeded gets only the listed changes above its stored version, as JSON merge patches on the stored branding, and keeps everything else. A fresh instance ignores the list. The merged model is validated with the same `BrandingPolicy.Validate` (using `Storage:R2:PublicBaseUrl`) and `EntryNoticePolicy.Validate` as `PUT /Settings` (`:131-132`). The slices and the new version are written in one `ISettingsService.Update`, which also invalidates the cache (`:135-136`).
- **Outcomes** (`:29-41`): `NotConfigured` (no path), `FileMissing`, `UpToDate`, `Applied`, `Rejected`.
- **Failure policy:** in **Production** an unreadable file, invalid JSON, `seedVersion < 1`, a bad `seedMigrations` entry or a validation failure **throws**, and the container fails to start (`:142-145`; `failFast = app.Environment.IsProduction()`, `DALExtensions.cs:321`). Elsewhere it logs an Error and applies nothing. A missing path or file is a no-op.
- **Interaction with admin edits:** between version bumps, admin edits win and survive restarts. A `PUT /Settings` body that omits `instanceSeedVersion` resets it to `0`, so the file re-applies on the next start and overwrites those edits (see [endpoints/Settings.md](endpoints/Settings.md)).
- Other one-time settings seeds in the same startup block: `coolingOffSeededV1` materialises the defaults (`DALExtensions.cs:296-301`); `showcaseSeededV1`/`aboutSeededV1` seed engine pages (`DALExtensions.cs:231-248,266-278`).
