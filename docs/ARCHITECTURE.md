# MyHub — Architecture Map

A 10-minute orientation. This is a **map, not a mirror**: it points at files and tells you what is
true slowly (boundaries, invariants, why a decision was made). It does not restate the code. For
per-type/member detail read the generated [C# API reference](api/) instead — this file never
duplicates it.

MyHub is a **deploy-per-customer** video hosting platform: one tenant per VPS, one Postgres, one
Stripe account, one R2 bucket. There is no multi-tenancy in the code — "the instance" is always
singular. Anything that would be a tenant column elsewhere is per-deploy configuration here.

---

## 1. Project layout

Backend solution: `MyHub.VideoHosting.sln`. Every project targets **net10.0**.

The architecture is a **layered monolith** — `API → Services → Contracts ← {DAL, Infrastructure}`,
DTOs shared by all. The target rules, the allowed-reference table, where each kind of code lives, and
the known violations are in **[ADR-001 — Layered monolith](architecture/ADR-001-layered-monolith.md)**.
The table below describes the projects as they are today; where it differs from the ADR, the ADR is
the target.

| Project | What it is for | What it must never depend on |
| --- | --- | --- |
| `MyHub.VideoHosting.API` | ASP.NET host: controllers, the `/account` JSON API, server-rendered marketing pages, background jobs, all DI wiring | — (it is the composition root) |
| `MyHub.VideoHosting.Contracts` | Interfaces + pure policy (`RoleNames`, `CoolingOffPolicy`, `VideoStorageKeys`, `PaymentMode`) | EF, ASP.NET, any provider SDK. Only references DTOs |
| `MyHub.VideoHosting.DTOs` | Wire + storage shapes (settings model, sections, announcements) | **everything** — it is the leaf, zero project references |
| `MyHub.VideoHosting.Domain` | Only `TokenCleanupWorker` + `AuthCodeGenerator` — no domain model. Scheduled for removal (ADR-001) | *(see trap 12 — it currently references DAL)* |
| `MyHub.VideoHosting.DAL` | `AppDbContext`, DAOs, repositories, migrations, startup seeders | API, Infrastructure |
| `MyHub.VideoHosting.DAL.Config` | `AddDataAccessLayer` + `MigrateAndPopulateDatabase` — the DAL's composition seam | API |
| `MyHub.VideoHosting.Services` | Application services (settings, pages, OAuth, entitlements, announcements) | Infrastructure (provider SDKs). Target: Contracts + DTOs only — today it still references DAL and Domain (ADR-001 §1.3) |
| `MyHub.VideoHosting.Infrastructure` | Outbound adapters: Stripe, Cloudflare R2, ffmpeg, invoices | DAL — it talks to Contracts, not to EF |
| `MyHub.Hosting` | Host helpers shared by API and Mailbox (`ForwardedHeadersTrust`) | everything |
| `MyHub.StripeEvents.MailboxService` | Standalone webhook receiver (see §2c) | the whole VideoHosting solution — it only sees `StripeEvents.DTOs` |
| `MyHub.StripeEvents.DTOs` | The one message contract shared by mailbox and API | everything |
| `…Tests` | Unit tests. CI runs them on every PR (`.github/workflows/pr-build.yml`) | — |
| `…IntegrationTests` | Real host + Testcontainers Postgres (`AppFixture.cs`). Needs Docker. CI runs it on every PR, in its own `pr-build.yml` job | — |

**The SPA is a different repository.** `CreativeCookies.VideoHosting.ClientApp` (React) lives beside
this one with its own remote, its own branches (`main` = prod, `dev`) and its own pipeline. Backend
commits never build or ship the SPA, and vice versa. `docs/` belongs to *this* repo.

Also here, deployed separately by `wrangler`, not by any pipeline in `.github/`:
`workers/media-delivery` (the R2 gatekeeper, §2b) and `workers/ref-redirect`.

---

## 2. The request paths that matter

### a. Login — custom OAuth2 + PKCE

MyHub is its own identity provider. There is no external IdP; `Program.cs:439` marks the hardcoded
issuer/audience as the reason why.

1. SPA redirects the browser to `GET /auth/authorize` — `Controllers/AuthController.cs:160`.
   Params are validated first; an unauthenticated caller is redirected to the SPA login page
   with an opaque `login_challenge` (`Auth/LoginChallenge.cs`).
2. The SPA signs in with `POST /account/login` (Identity cookie) and follows the returned `next`, the rebuilt
   `/auth/authorize` URL, which mints an authorization
   code bound to `client_id` + `redirect_uri` + `code_challenge` and redirects back with `code` and
   `state` (`AuthController.cs:183-192`).
3. SPA posts the code + `code_verifier` to `POST /auth/token` (`AuthController.cs:201`). Two grants:
   `authorization_code` and `refresh_token`. The response sets two **HttpOnly cookies** —
   `stac` (access JWT) and `ltrt` (refresh token). The SPA never sees a token value.
4. Every subsequent API call carries the cookies. The JwtBearer handler lifts the token out of the
   `stac` cookie in `OnMessageReceived` (`Program.cs:441-449`).
5. `GET /auth/isAuthenticated` (`AuthController.cs:68`) validates `stac` and *also* signs the user
   into the Identity application cookie, so the two schemes stay in sync.

**Two authentication schemes coexist and both are load-bearing** (`Program.cs:405-456`):

- `JwtBearer` (the `stac` cookie) — most JSON API endpoints.
- `IdentityConstants.ApplicationScheme` — the `/account/manage` API, `/auth/authorize` *and* some API endpoints
  (e.g. `POST /Processing/upload`, `/Processing/thumbnail/{id}` — `ProcessingController.cs:65,255`).

Every `[Authorize]` in the API names its scheme explicitly rather than inheriting the default. When
you add an endpoint, pick the scheme its caller actually holds and say so.

### b. Upload → playback

1. **Presign.** `POST /Processing/presign` (`ProcessingController.cs:157`). Admission control runs
   *before* any URL is issued — extension/MIME allowlist, per-file cap, instance storage quota
   (`IUploadValidator`, configured at `Program.cs:348-363`). The **server** chooses the key:
   `sources/{jobId}/source{ext}` (`ProcessingController.cs:176`). An optional second presigned PUT
   is issued for a poster.
2. **Direct PUT to R2.** The browser uploads straight to R2 — `ClientApp/src/components/FilmUpload.js:186-251`.
   The API is not in the data path.
3. **Complete.** `POST /Processing/complete` (`ProcessingController.cs:197`) re-checks that the key
   is one this server presigned (`sources/{jobId}/…`, line 205) and re-runs admission against the
   server-chosen key, then writes a `ProcessingJob` row and enqueues Hangfire (line 243).
4. **Transcode.** `API/BackgroundJobs/VideoProcessingJob.cs:59` — ffmpeg HLS ladder via
   `IHlsLadderTranscoder`, output uploaded to `videos/{jobId}/…` (line 100), public poster written to
   `thumbnails/{metadataId}.jpg` (line 130). Note the two different ids: **video objects are keyed by
   jobId, posters by metadata id.** `Contracts/Infrastructure/Storage/VideoStorageKeys.cs` is the one
   place that resolves this.
5. **Playback URL.** `GET /Playback/{videoId}` (`PlaybackController.cs:39`) is `[AllowAnonymous]` by
   design: public videos must play for logged-out visitors. It authenticates `stac` *if present*, then
   defers the whole decision to `IContentAccessResolver`. 401 means "session lapsed, refresh and
   retry"; 403 means "you genuinely may not have this" (`PlaybackController.cs:59-66`).
6. **Gated delivery.** `Infrastructure/Storage/R2PlaybackUrlProvider.cs:31` mints
   `{PublicBaseUrl}/videos/{id}/master.m3u8?token=…&exp=…` where
   `token = base64url(HMAC_SHA256(PlaybackSigningSecret, "{id}:{exp}"))`.
   `workers/media-delivery/src/index.ts` recomputes that HMAC from the path and 403s a mismatch. The
   Worker is deliberately **tier-agnostic** — it knows only "valid token or not". All tier logic lives
   in the API. The shared secret must be identical on both sides (`R2_PLAYBACK_SIGNING_SECRET` /
   `wrangler secret put MEDIA_SIGNING_SECRET`).
   The Worker rewrites `.m3u8` bodies so child URIs inherit the same token — players do not reliably
   propagate query strings to sub-requests.

### c. Payment → entitlement

Stripe webhooks do **not** hit the API directly.

1. Stripe → `MyHub.StripeEvents.MailboxService` (`Controllers/MailboxController.cs:22`),
   a separate container on its own host. It reads the raw body + `Stripe-Signature` and publishes a
   `StripeEventDTO` verbatim onto RabbitMQ. It validates nothing and touches no database.
2. The API consumes it in `Infrastructure/Stripe/StripeMessageReceiver.cs:24`, verifies the signature,
   and **filters by this instance's connect account id** — the same broker can fan out to several
   instances.
3. `checkout.session.completed` (mode=payment) resolves the line-item price → `ContentPrice` → grants
   an entitlement (`StripeMessageReceiver.cs:203-250`), honouring cooling-off (`CoolingOffPolicy`) by
   setting `Entitlement.AccessFromUtc` rather than withholding the row. Subscription checkouts inside
   a cooling-off window are *scheduled* through Hangfire instead (line 327).
4. Checkout itself is started by the SPA at `POST /StripeCheckout/CreateSession` /
   `CreateContentSession` (`StripeCheckoutController.cs:54,139`), which 503s when payments are off.

### d. Per-instance settings — admin write, public read

The settings model is **one typed C# class serialized into a single `jsonb` column** of a singleton
row. Adding a setting is a property on `DTOs/Settings/MyHubSettingsModel.cs` — *no migration*.

- **Write:** admin panel → `PUT /Settings` (`SettingsController.cs:54`) → `ISettingsService.Update`
  (`Services/SettingsService.cs:44`) → upsert + `_cache.Remove` (line 58). Live immediately, no
  restart. `PUT` **replaces the whole model**, so the SPA read-modify-writes
  (`ClientApp/src/components/Admin/adminApi.js:135`).
- **Public read:** `GET /Settings/public` (`SettingsController.cs:36`) is `[AllowAnonymous]` against
  an otherwise admin-only controller and returns a **hand-picked projection** (`PublicConfigModel`),
  not the model. That is the point: a setting added tomorrow cannot leak by default.
- **SPA:** `ClientApp/src/components/Config/PublicConfigContext.js:25` fetches it once per app load.

---

## 3. Data model — the tables that carry a rule

Everything is in `DAL/Contexts/AppDbContext.cs`. Most tables are unremarkable; these encode rules.

- **`Entitlements`** — "this user owns this target forever". Two indexes over the same columns, on
  purpose (`AppDbContext.cs:165-177`):
  - a plain lookup index for the access resolver;
  - `IX_Entitlements_UserId_TargetType_TargetId_Active`, **unique and filtered on
    `"WithdrawnAtUtc" IS NULL`**. The filter is what makes two required things possible at once:
    withdrawn rows survive as history, and a buyer who withdrew may lawfully re-purchase. The
    uniqueness is enforced by the DB so a redelivered webhook cannot slip a second grant past the
    application-level idempotency check.
  - It uses the **named** `HasIndex` overload deliberately — an unnamed one would silently
    *reconfigure* the lookup index into a partial one and leave unfiltered queries without an index.
  - `AccessFromUtc` is how cooling-off is enforced server-side (the row exists; access starts later).
- **`ContentPrices`** — unique filtered on `"Active" = true` per target (`AppDbContext.cs:187-189`),
  so "is this buyable, and at what price" is never ambiguous.
- **`MyHubSettings`** — one jsonb `Data` column; a CHECK constraint makes a second row impossible.
- **`InstanceSecrets`** — the client's own OpenAI key, encrypted with ASP.NET Data Protection. See
  the `dataprotection_keys` trap in §7.
- **`Pages`** — Section Engine content. `Slug` unique; `IsHome` unique filtered on `"IsHome" = true`.
- **`Announcements` / `AnnouncementDismissals` / `AnnouncementSeedLog`** — MyHub news, seeded from
  `.changes/*.md` at startup (`DAL/Seed/AnnouncementSeeder.cs`), the seed log making it idempotent.
- **`VideosMetadata`** — `JobId` is the explicit link to the R2 key namespace; `CommentsEnabled`
  defaults true with `ValueGeneratedNever` so an explicit `false` is actually written.

---

## 4. Cross-cutting mechanics

- **DI**: all of it in `API/Program.cs` (`:231-497`). There are no per-assembly `AddXxx()` modules
  except `AddDataAccessLayer`, `AddInfrastructureConfiguration`, and `AddMyHubMessaging`.
- **Configuration precedence**: standard ASP.NET — `appsettings.json` → `appsettings.{Env}.json` →
  environment variables (what the VPS uses; `deploy/docker-compose.yml` supplies them from `.env`) →
  user-secrets in Development. Two local conventions worth knowing:
  - flat env-var names win over nested keys (e.g. `UPLOAD_MAX_FILE_SIZE_BYTES` beats
    `Upload:MaxFileSizeBytes`; see `Program.cs:333-363`);
  - a DB-stored secret can outrank an env var — the admin-panel OpenAI key beats `OpenAI__ApiKey`.
- **Migrations**: applied **at API container startup**, not by the pipeline —
  `Program.cs:512` → `DAL.Config/DALExtensions.cs:81` → `db.Database.Migrate()` (line 86). Seeders
  run in the same call.
- **Background work**: three different mechanisms, don't conflate them.
  - *Hangfire* (Postgres storage, `WorkerCount = 2`, `Program.cs:228`) — transcode jobs and deferred
    subscriptions. The cap is deliberate: 15 concurrent 4K ffmpeg ladders would OOM the box.
  - *`IHostedService`* — `TokenCleanupWorker`, `ProcessingRecoveryService` (re-enqueues jobs
    interrupted by a restart), `ThumbnailBackfillService`.
  - *MassTransit consumers* — the Stripe event pipeline.
- **Logging**: Serilog, configured in `Program.cs` (`builder.Host.UseSerilog`). Console always
  (captured by Docker); files in Development only. Application Insights was removed (KAN-191).
- **Localization**: `en-US` default, `pl-PL` via the culture cookie or `Accept-Language`. Thread UI culture is pinned at
  `Program.cs:73` because out-of-request work (the Stripe consumer's invoice email) never passes
  through `UseRequestLocalization` and would otherwise pick up the host OS culture.
- **Output caching**: opt-in per endpoint via `[OutputCache(PolicyName = "MarketingPage")]` only —
  there is no base policy, so no existing route is affected (`Program.cs:492`).

---

## 5. Provider abstractions — recipes

All three follow the same shape: `IXProvider` + `IXProviderResolver`, several implementations
registered, the resolver picking one by an enum. Copy the shape.

**Payments** (`Contracts/Payments/`, `Infrastructure/Payments/`). Selected by `PaymentMode`
(`None` | `Standalone` | `Connect`) from the `PaymentMode` env var; unset ⇒ `None` ⇒
`NullPaymentProvider`, which logs and no-ops. To add a provider:

1. Add a value to `Contracts/Payments/PaymentMode.cs`.
2. Implement `IPaymentProvider` (subclass `StripePaymentProviderBase` if it is Stripe-shaped;
   otherwise implement the interface directly) and set `Mode` to your new value.
3. Add it to the **explicit array** passed to `PaymentProviderResolver` in
   `Infrastructure/ServiceCollectionExtension/ServiceCollectionExtension.cs:82`. Unlike the storage
   providers, this one is not DI-collected — a provider you only `AddScoped` is invisible here.
   `IPaymentProvider` itself is then resolved from the configured mode (line 88).
4. Mirror the env var in `deploy/docker-compose.yml` **and** `deploy/staging/docker-compose.staging.tmpl.yml`.
5. Cover it in `Tests/Payments/PaymentProviderPolicyTests.cs`.

**Video storage** (`Contracts/Infrastructure/Storage/`, `Infrastructure/Storage/`). Selected by
`VideoFormat` (`TwoD` → R2, `VR` → a throwing stub). Implement `IVideoStorageProvider`, set `Format`,
register as another `IVideoStorageProvider` singleton (`Program.cs:315-317`). Note the current
reality: **both 2D and VR sources and ladders live in R2**, so presign and playback resolve
`VideoFormat.TwoD` unconditionally (`ProcessingController.cs:180`, `PlaybackController.cs:72`) rather
than by the video's own format. The VR seam exists but is not on any live path.

**Playback URLs** — same pattern, `IPlaybackUrlProvider` / `…Resolver` (`Program.cs:322-323`). A new
one must agree with whatever edge component verifies its tokens.

---

## 6. Deploy topology

`deploy/docker-compose.yml`, one compose project named `deploy` per box. Two boxes: **UK = prod**
(`master` / ClientApp `main`), **APAC = dev** (`dev` on both repos).

| Service | What it is | Rolled by CI? |
| --- | --- | --- |
| `traefik` | TLS edge, **file provider**, Let's Encrypt via DNS-01 | **No** |
| `db` | Postgres 16, volume `postgres_data` | **No** |
| `rabbitmq` | MassTransit transport | **No** |
| `api` | This repo's API image (Hangfire in-process, ffmpeg baked in) | Yes — backend `deploy.yml` |
| `mailbox` | Stripe webhook receiver | Yes — backend `deploy.yml` |
| `clientapp` | SPA behind nginx | Yes — **the ClientApp repo's own** `deploy.yml` |

Pipelines (`.github/workflows/deploy.yml` here, and the twin in the ClientApp repo): build → push to
GHCR tagged `:{branch}` and `:{sha}` → the self-hosted runner on the box pulls the **sha** tag and
runs `docker compose up -d --no-deps api mailbox`. The two pipelines share the compose project and
serialize their compose step with a host `flock`. `deploy/.env` and `deploy/traefik-dynamic/` are
rsync-**excluded** — they are owned by the box, not by git.

Only in `.env` (never in git): DB/RabbitMQ passwords, `JWT_SECRET_KEY`, `ADMIN_PASSWORD`, SMTP,
Stripe keys, `R2_*` including `R2_PLAYBACK_SIGNING_SECRET`, `CF_DNS_API_TOKEN`, `OPENAI_API_KEY`,
and `MARKETING_PATHS`.

Manual / owner-only: `deploy/render-traefik-config.sh` (run before `up` after any routing change),
Cloudflare Worker deploys (`wrangler`), DNS, and anything under `deploy/staging/`.
`deploy/RUNBOOK.md` is the operational companion to this section.

---

## 7. Invariants and traps

The expensive-to-rediscover list. Each was checked against the code on this branch.

1. **A deploy only ever recreates `api` and `mailbox`.** `deploy.yml` runs
   `docker compose up -d --no-deps api mailbox`. Traefik, db, rabbitmq and clientapp are never
   touched. A change to compose's traefik section, or to `render-traefik-config.sh`, is **inert until
   a human runs the script and recreates Traefik by hand**.

2. **Traefik routing is not in `docker-compose.yml`.** Traefik runs the *file* provider
   (`--providers.file.directory=/dynamic`) because its Docker-socket client pins API 1.24, which
   Docker Engine ≥ 29 rejects, so container labels would be ignored. Routing is rendered into
   `traefik-dynamic/dynamic.yml` by `deploy/render-traefik-config.sh`; edit the script.
   That script also holds two switches invisible from compose: `MARKETING_PATHS` decides which bare
   slugs are served by the SSR Section Engine instead of the SPA, and `SHOWCASE_REDIRECT_URL` (empty by
   default) turns `/showcase` into a 301.

3. **Enums are ordinal by default — names are opt-in, per type.** There is deliberately **no** global
   `JsonStringEnumConverter` on `AddControllers()`; the reasoning is written down in
   `DTOs/Settings/CoolingOffMode.cs:21-36` and `DTOs/Announcements/AnnouncementKind.cs:19-32` (a
   global converter in `options.Converters` *outranks* a type-level `[JsonConverter]`, so it would
   silently override the strict per-type ones). Consequence: **a new enum on an SPA-facing contract
   serialises as a number unless you add `[JsonConverter(typeof(JsonStringEnumConverter<T>))]` to
   it.** KAN-43 shipped a completely dead admin toggle exactly this way. `/Settings/public` sidesteps
   the question by calling `.ToString()` by hand (`SettingsController.cs:43`).

4. **EF migrations run at API container startup, not as a pipeline step.** A failing migration means
   the container does not start — the deploy looks green and the site is down. Check container logs,
   not the workflow. (`Program.cs:512`, `DALExtensions.cs:86`.)

5. **Two startup gates fail fast.** `JwtSigningKey.Create` (`Program.cs:179`, requires ≥ 32 bytes) and
   the admin seed (`AdminPassword.Read` + `AdminSeeder`). There is no default admin password. In
   Production a set-but-short `ADMIN_PASSWORD` fails startup; a missing one fails startup only when no
   admin exists yet (an instance that already has an admin starts normally). Non-prod generates a random
   unlogged password instead. A failed admin create is logged at Error and, in Production, fails startup
   if no admin exists afterwards. Neither value is ever logged.

6. **Video bytes do not traverse the API on the path the SPA uses.** Presign → direct PUT to R2 →
   complete. That is why no proxy body-size limit applies to uploads. **But the legacy through-API
   multipart `POST /Processing/upload` still exists** (`ProcessingController.cs:62`) with a 2 GB
   `MultipartBodyLengthLimit` (`Program.cs:214-217`); anything hitting *that* endpoint spools the whole
   file through the API to `/tmp`. Treat the invariant as "the SPA path", not "the API cannot".

7. **ACME uses DNS-01, so the origin need not be reachable from Let's Encrypt.** Confirmed in the
   traefik `command:` block. This is what makes putting any host behind the Cloudflare proxy safe —
   the earlier TLS-ALPN-01 setup turned proxying into a silent renewal failure. A wrongly-scoped
   `CF_DNS_API_TOKEN` breaks *issuance* only; existing certs keep serving.
   ⚠ Whether `api.myhub.com.pl` is currently proxied is a DNS fact, not a repo fact — and
   `Program.cs:210-211` still carries a **stale comment claiming it is DNS-only**. Trust DNS, not that
   comment.

8. **`PublicConfigProvider` is mounted outside `AuthProvider`** (`ClientApp/src/App.js:14-15`), so
   nothing authenticated can live in it. `AnnouncementsProvider` is inside, precisely because its
   fetch *is* authenticated and a boot-time 401 there has historically tripped a re-authorize loop.

9. **`dataprotection_keys` is no longer just a login-session volume.** It now also encrypts
   `InstanceSecrets` (the customer's own OpenAI key). Losing it logs everyone out *and* makes stored
   secrets permanently undecryptable — it degrades safely (falls back to the env var, logs a warning)
   but the customer must re-enter their key. Never `docker compose down -v` on a live instance.

10. **Moderation fails open.** With no OpenAI key resolved (none stored, `OPENAI_API_KEY` unset) —
    or with a revoked one — every comment is written unmoderated and only a log line says so. A key
    set through the admin panel is probed before it is stored; the env var is not.

11. **The Production exception handler serializes the whole exception to the response**
    (`Program.cs:533-547`), stack trace included. Reality vs intent: this is a debugging affordance
    left in a customer-facing build, not a considered contract.

12. **Layering is inverted in one place:** `Domain` references `DAL`
    (`MyHub.VideoHosting.Domain.csproj`). Do not treat `Domain` as a dependency-free core.
    It is not the only inversion: Services → DAL and three controllers injecting `AppDbContext` are
    catalogued in [ADR-001 §1](architecture/ADR-001-layered-monolith.md), which also sets the target.

13. **The only connection string is `DefaultConnection`** (`Program.cs:149`, env
    `ConnectionStrings__DefaultConnection`), pointing at Postgres. The old SQL Server LocalDB key
    `ConnectionStrings:AppDbContextConnection` was read by nothing and was removed from
    `appsettings.json` (KAN-192). Do not reintroduce it.

14. **CI runs unit and integration tests.** `pr-build.yml` has two parallel jobs: the solution build with
    `MyHub.VideoHosting.Tests`, and `IntegrationTests` on Testcontainers (KAN-199). It runs on
    PRs into `dev` and `master`.

---

## 8. Where to look first

| Task | Open these |
| --- | --- |
| Add an instance setting | `DTOs/Settings/MyHubSettingsModel.cs` (property — no migration), `Services/SettingsService.cs`, `Controllers/SettingsController.cs` (add to `PublicConfigModel` **only** if it must be anonymous), then the SPA admin section |
| Add an API endpoint | The controller, plus `Program.cs:405-485` to choose the auth scheme; name the scheme explicitly. Enum on the contract? See trap 3 |
| Change access / gating rules | `Services/ContentAccessResolver.cs` — the single authority. Do **not** re-implement the admin bypass in a controller |
| Change playback or the media edge | `Infrastructure/Storage/R2PlaybackUrlProvider.cs` **and** `workers/media-delivery/src/index.ts` — they share an HMAC contract and must change together |
| Change the transcode pipeline | `API/BackgroundJobs/VideoProcessingJob.cs`, `Infrastructure/Video/HlsLadderTranscoder.cs`, timeouts at `Program.cs:333-342` |
| Add a payment or storage provider | §5 recipes |
| Touch deploy / routing | `deploy/docker-compose.yml`, `deploy/render-traefik-config.sh`, `.github/workflows/deploy.yml`, `deploy/RUNBOOK.md` — and remember traps 1 and 2 |
| Change the DB schema | `DAL/Contexts/AppDbContext.cs`, then `dotnet ef migrations add`. It applies at container startup (trap 4) |
| Debug "deploy went green but the site is down" | API container logs first — almost always a failed migration or a fail-fast startup gate (traps 4, 5) |

---

*Written 2026-08-08 (KAN-61) against `dev`. Provider/API detail intentionally omitted — see
[the generated reference](api/).*
