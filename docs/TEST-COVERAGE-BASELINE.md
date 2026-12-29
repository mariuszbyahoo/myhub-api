# Test Coverage Baseline — MyHub

Generated 2026-07-13 on branch `sfw-mvp`. **Read-only analysis** — no production/app code was changed to produce these numbers. Tooling: `coverlet.collector` (already referenced by both test projects) + `dotnet-reportgenerator-globaltool` for .NET; Istanbul (`react-scripts test --coverage`) for the ClientApp.

Regenerate (**canonical** — `coverage.runsettings` bakes in the meaningful exclusions, so the collected numbers ARE the true denominator; no post-filter needed):
```
# CANONICAL: the runsettings excludes Migrations / AppDbContextModelSnapshot / Program /
# AspNetCoreGeneratedDocument.* / *.Designer / *.DTOs at collection time.
dotnet test --settings coverage.runsettings --collect:"XPlat Code Coverage" --results-directory ./CoverageResults
reportgenerator -reports:"CoverageResults/**/coverage.cobertura.xml" -targetdir:CoverageResults/report -reporttypes:"Html;TextSummary"

# RAW view (no exclusions — inflated by generated EF code; kept only for the raw-vs-meaningful comparison below):
dotnet test --collect:"XPlat Code Coverage" --results-directory ./CoverageResults-raw
reportgenerator -reports:"CoverageResults-raw/**/coverage.cobertura.xml" -targetdir:CoverageResults-raw/report -reporttypes:"Html;TextSummary"

cd ../CreativeCookies.VideoHosting.ClientApp && CI=true npx react-scripts test --coverage --watchAll=false
```
> **Superseded (2026-12-23):** the PR checks now gate on coverage, and `coverage.runsettings` no longer excludes `DTOs` and `Program`. Rule, exclusions, thresholds and commands: `docs/testing.md`. The figures below are the July 2026 measurement.

Test run at capture: **125 unit + 54 integration** (.NET, all green) · **jest 15 passed / 1 pre-existing failure** (`App.test.js` router — known, ignored).

---

## Headline

| Scope | Line | Branch | Method/Func |
|---|---|---|---|
| **Backend — RAW** (nothing excluded) | **65.7%** | **18.7%** | 41.1% |
| **Backend — MEANINGFUL** (EF migrations/snapshot, `Program`, generated Razor views, DTOs excluded) | **29.6%** | **21.6%** | 34.3% |
| **ClientApp (jest/Istanbul)** | **6.3%** | **5.3%** | 1.8% |
| **esbuild island** `islands/video-showcase.tsx` | **0% — not measured** | — | — |

> **Why RAW > MEANINGFUL (counterintuitive but honest):** the raw 65.7% is *inflated* by auto-generated EF code that **executes** but isn't hand-written logic — chiefly the enormous `AppDbContextModelSnapshot` (built on every `DbContext` model-build) and the `Migrations` `Up/Down` (run by `db.Database.Migrate()` in the integration host). Those count as thousands of "covered" lines. Removing them (and the pure `DTOs`, `Program` bootstrap, and generated Razor views) drops the figure to the true coverage of hand-written non-view logic: **29.6%**. Both are shown so nothing is hidden.
>
> **Coverage blind spot (undercount):** the Marketing Razor views (`Marketing/**/*.cshtml` → `AspNetCoreGeneratedDocument.*`) show **0%** in coverlet because they're runtime-compiled, **but they ARE exercised** by the integration render tests (`PagesTests`, `L3cSectionTypesTests`, `VideoShowcaseIslandTests`). Their real coverage is meaningfully > 0; the tooling just can't attribute it.
>
> **esbuild island:** `islands/video-showcase.tsx` is built by esbuild **outside** the CRA/webpack+jest graph, so jest never sees it — it appears in **no** coverage report (0 mentions in the lcov). It has **zero automated test coverage** today.

---

## Per-assembly (RAW line %)

| Assembly | Line % | Note |
|---|---|---|
| MyHub.StripeEvents.DTOs | 100% | trivial DTO |
| MyHub.VideoHosting.DAL | 85.9% | **inflated** by the model snapshot + migrations (auto-gen) |
| MyHub.VideoHosting.Contracts | 71.8% | interfaces + small DTOs |
| MyHub.VideoHosting.DTOs | 58% | pure data models |
| MyHub.VideoHosting.Domain | 52% | |
| MyHub.VideoHosting.DAL.Config | 45.2% | seeders |
| MyHub.VideoHosting.Services | 44% | engine/promo/access covered; OAuth/IdP not |
| MyHub.VideoHosting.Infrastructure | 22.3% | R2 playback covered; Stripe/transcode not |
| MyHub.VideoHosting.API | 20.3% | **dragged down** by generated Razor + scaffolded Identity pages (0%) |

---

## Per-major-class (RAW line %) — the classes that matter

**Well covered (the Section Engine + promo/access/settings core — the recently-built surface):**

| Class | Line % | Tested by |
|---|---|---|
| `PageService` | 100% | unit + integration |
| `SettingsService` | 100% | unit + integration |
| `ContentAccessResolver` | 100% | unit |
| `PromoEligibility` | 100% | unit |
| `AboutPromoService` | 100% | unit |
| `PagesController` (public SSR) | 100% | integration |
| `MarketingSeo` / `MarketingSeoBuilder` | 100% | unit + integration |
| `PaymentProviderResolver` | 100% | unit |
| `SectionRenderer` | 97.4% | integration |
| `CtaLinkResolver` | 93.7% | unit + integration |
| `PlaybackController` (incl. 403 gate) | 91.6% | integration |
| `R2PlaybackUrlProvider` (HMAC token) | 90.3% | integration |
| `PlaybackUrlProviderResolver` | 87.5% | integration |
| `AdminPagesController` (draft/publish/OutputCache) | 85.1% | integration |
| `AccessService` | 59.4% | unit |
| `FilmService` | 52.9% | unit |
| `HlsLadderTranscoder` (arg building) | 42.2% | unit |

**Low / zero — the risk surface:**

| Class | Line % | Area |
|---|---|---|
| `VideoProcessingJob` | **0%** | transcode pipeline (Hangfire job) |
| `JwtGenerator` | **0%** | auth / token minting |
| `AuthCodeGenerator` | **0%** | OAuth PKCE |
| `EmailService` | **0%** | email |
| `StripeProductsService` / `StripeCustomerService` / `ConnectAccountsService` | **0%** | payments |
| `StripeAccountsController` | **0%** | payments (Connect onboarding) |
| `ProcessRunner` | **0%** | transcode (ffmpeg exec) |
| `AboutPageService` | **0%** | legacy About HTML (superseded by engine) |
| `StripePaymentProviderBase` | 4.2% | payments |
| `RefreshTokenRepository` | 6.4% | auth |
| `MyHubUserManager` / `MyHubSignInManager` | 6.7% / 9.2% | IdP |
| `ClientStore` | 8.3% | OAuth client validation |
| `RefreshTokenService` | 13.1% | auth |
| `AuthController` (PKCE authorize/token) | 13.6% | **auth — the whole OAuth2/PKCE flow** |
| `StripeProductsController` / `StripeCheckoutController` | 17.4% / 27.5% | payments |
| `CheckoutService` | 17.9% | payments |
| `OAuthClientService` | 20% | OAuth |
| `ThumbnailGenerator` | 21% | transcode |
| `R2VideoStorageProvider` (upload path) | 31.6% | storage |
| `StripeConnectPaymentProvider` | 37.5% | payments |
| `AuthorizationCodeService` | 41.1% | OAuth |
| `AccessTokenService` | 50% | auth |
| `StripeStandalonePaymentProvider` | 55.5% | payments |

---

## HOW it's tested — UNIT vs INTEGRATION map

**UNIT (122 facts, `…Tests` project — real services/logic over EF InMemory + pure functions):**
- **Section Engine core:** `SectionEngineTests`, `SectionTypesTests` (polymorphic round-trip incl. out-of-order discriminator), `PageServiceTests` (draft/publish/cache state machine), `CtaLinkResolverTests` (L2), `MarketingSeoBuilderTests` (L4 SEO), `ShowcaseContentSeedTests` / `AboutContentSeedTests` (content-seed builders).
- **Promo / access:** `AboutPromoServiceTests`, `EntitlementAccessTests` (ContentAccessResolver/AccessService), `AccessStateBindingTests`, `FilmsAccessEndpointTests`, `FilmDeleteTests`.
- **Settings / role:** `SettingsServiceTests`, `CanonicalRoleContractTests`.
- **Payments (abstraction only):** `PaymentProviderTests` (resolver → provider selection), `StripeWebhookFailLoudTests`.
- **Transcode (args/failure logic only, not the job run):** `HlsLadderArgsTests`, `VrLadderTests`, `FfmpegStderrTests`, `TranscodeFailureHandlerTests`.

**INTEGRATION (51 facts, `…IntegrationTests` — real host + Testcontainers Postgres, HTTP boundary + real DB + Razor render):**
- **Section Engine surface:** `PagesTests` (public SSR + SEO head), `AdminPagesTests` (create/draft/publish + **OutputCache eviction** + meta + admin-gate), `L3cSectionTypesTests` (render each type), `VideoShowcaseIslandTests` (island render + promo-gated playback descriptor + 403), `SettingsTests`, `VersionTests`.
- **Playback / promo / access:** `PromoInvariantsTests` (anonymous promo 200 vs gated 403), `PlaybackMappingTests` (metadataId↔jobId), `AccessStateMatrixTests`, `DeoVRTests`, `PresignedUploadTests`, `PriceReconciliationTests`, `SubscriptionSerializationTests`.
- **Auth (surface only):** `AuthChallengeTests` (401/403 challenge shape), `RoleContractHttpTests`. **NB:** these exercise the *gate*, not the OAuth2/PKCE *flow* — hence `AuthController` is still only 13.6%.
- `SmokeTests` (boot + basic endpoints).

**Bottom line:** the Section Engine, promo carousel, playback gating, access resolver, settings, and CTA/SEO are covered by **both** unit and integration. The **auth/OAuth, Stripe service calls, transcode job, and email** are essentially untested.

---

## RANKED GAP LIST toward 100% — highest RISK first

> Ranked by blast-radius × current-coverage, not by lowest %.

1. **🔴 OAuth2 / PKCE IdP flow — CRITICAL, effectively ZERO on the core.**
   `AuthController` 13.6%, `JwtGenerator` **0%**, `AuthCodeGenerator` **0%**, `AuthorizationCodeService` 41.1%, `AccessTokenService` 50%, `RefreshTokenService` 13.1%, `ClientStore` 8.3%, `MyHubSignInManager`/`MyHubUserManager` <10%.
   *This is how every user authenticates and how the SPA gets its `stac` token.* A regression here logs everyone out or opens an auth hole, and almost none of it is tested.
   **A test would need:** an integration flow that drives `/auth` authorize → code → token exchange with a real PKCE `code_verifier`/`code_challenge`, asserting the minted JWT's issuer/audience/role claims, refresh-token rotation, and that a bad `code_verifier`/expired code/invalid client is rejected. Unit-test `JwtGenerator` (claims + signature) and `AuthCodeGenerator` directly.

2. **🔴 Payment layer — the Stripe SERVICE calls, near-zero (abstraction is fine).**
   `PaymentProviderResolver` 100% and provider selection tested, BUT `StripeProductsService`/`StripeCustomerService`/`ConnectAccountsService` **0%**, `StripePaymentProviderBase` 4.2%, `CheckoutService` 17.9%, `StripeCheckoutController` 27.5%, `StripeAccountsController` **0%**.
   *Money path.* PaymentMode selection is safe; what happens *after* selection (creating products/prices/customers/checkout sessions, Connect onboarding) is not.
   **A test would need:** the Stripe SDK faked (as `FakeStripeProductsService` already is for some tests) to assert the request shapes + `PaymentMode=None/Standalone/Connect` branching, checkout-session creation, application-fee math, and webhook → entitlement. Extend the existing `PaymentProviderTests`/`PriceReconciliationTests` down into the service calls.

3. **🟠 Transcode pipeline — the job itself is ZERO.**
   `VideoProcessingJob` **0%**, `ProcessRunner` **0%**, `ThumbnailGenerator` 21%; only the *arg building* (`HlsLadderTranscoder` 42%, `VrLadderTests`, `HlsLadderArgsTests`) is unit-tested.
   *Upload→playable is core product.* The orchestration (Hangfire job: transcode → thumbnail → persist keys/JobId → R2) has no coverage.
   **A test would need:** `VideoProcessingJob` with faked `IHlsLadderTranscoder`/`IThumbnailGenerator`/`IVideoStorageProvider` to assert it persists `JobId`/HLS path/thumbnail and handles failure via `TranscodeFailureHandler` (already unit-tested in isolation). A real-ffmpeg smoke exists as a throwaway, not in CI.

4. **🟡 Playback HMAC token gating + 403 — GOOD, keep it.**
   `PlaybackController` 91.6%, `R2PlaybackUrlProvider` 90.3% (token signing), `PlaybackUrlProviderResolver` 87.5%; the anonymous-promo-200-vs-gated-403 matrix is covered (`PromoInvariantsTests`, `VideoShowcaseIslandTests`, `AccessStateMatrixTests`). **No critical gap.** Minor: subscriber/entitled 200 paths and token-expiry edge could be added.

5. **🟢 Section Engine publish / OutputCache / cache-invalidation — GOOD.**
   `PageService` 100%, `AdminPagesController` 85.1%; publish copies Draft→Published, in-memory invalidate, and **OutputCache tag eviction** are all exercised end-to-end (`AdminPagesTests`). No gap.

6. **🟢 R2 / Worker URL issuance — mostly GOOD.**
   `R2PlaybackUrlProvider` 90.3% (signed playback URL). Gap: `R2VideoStorageProvider` upload path 31.6% (covered indirectly by delete/presign tests; direct upload less so).

7. **🟢 MyHubSettings — DONE.** `SettingsService` 100% (unit + integration, incl. runtime cache-invalidate).

8. **🟠 Email — ZERO.** `EmailService` **0%**. Account-activation / reset / invoice mails are untested (Razor template render + SMTP send). A test would fake SMTP and assert the rendered template + recipient.

9. **⚪ ClientApp (jest 6.3%) + the esbuild island (0%, unmeasured).**
   The SPA is almost entirely untested by jest (only pure helpers like `PagesAdmin.helpers` + a couple suites; `App.test.js` fails on the Router in the test env). `PagesAdmin.js` (the whole Section Engine editor) is 8.5%. The island `islands/video-showcase.tsx` (fetch descriptor → hls.js → inline play) is **outside the jest graph → 0% and invisible**; it would need its own test runner (e.g. a small vitest/esbuild-test harness or a Playwright e2e) to cover the mount/play path.

**CRITICAL paths with effectively ZERO coverage:** OAuth2/PKCE token minting (`JwtGenerator`, `AuthCodeGenerator`), the Stripe service calls (`StripeProductsService`/`CustomerService`/`ConnectAccountsService`, `StripeAccountsController`), the transcode job (`VideoProcessingJob`, `ProcessRunner`), and `EmailService`.

---

## Test-project → responsibility map

| Project | Runner / seam | Owns | Coverage strength |
|---|---|---|---|
| `MyHub.VideoHosting.Tests` (unit, 122) | xUnit + **EF InMemory** + pure functions; `FakeStripeProductsService` for payments | service/domain logic in isolation: Section Engine service + builders, promo/access/entitlement rules, settings, role contract, CTA/SEO, transcode **arg/failure logic**, payment provider **selection** | Deep on **business rules** that don't need a DB or HTTP |
| `MyHub.VideoHosting.IntegrationTests` (integration, 51) | xUnit + **`WebApplicationFactory<Program>` + Testcontainers Postgres** (real schema, partial-unique indexes, cascade FKs); `PaymentMode=Standalone` + fake Stripe | HTTP boundary + real DB + Razor render: public SSR pages + SEO head, admin draft/publish/**OutputCache**/meta/gate, section-type render, VideoShowcase island contract + promo-gated playback, promo access matrix (200/403), settings, price reconciliation, presigned upload, DeoVR, `/version`, role/auth **challenge** shape | Deep on the **wired system** (controllers, DB, render, access gate) |

Neither project covers: the OAuth2/PKCE **flow**, Stripe **service** internals, the transcode **job**, `EmailService`, or the ClientApp/island runtime.

---

## Update — Phase 1.1: OAuth2/PKCE IdP flow (2026-07-14)

Drove the OAuth token/authorize surface from near-zero to high line+branch coverage (test code only — no
production behaviour change). Measured with the canonical `coverage.runsettings` command above (merged unit +
integration cobertura). **+70 tests** (unit 125→174, integration 54→75).

| Class | line before → after | branch before → after |
|---|---|---|
| `JwtGenerator` | 0.0% → **100.0%** | 0.0% → **100.0%** |
| `AuthCodeGenerator` | 0.0% → **100.0%** | n/a (0 branches) |
| `AuthorizationCodeService` | 37.5% → **100.0%** | n/a |
| `AccessTokenService` | 42.9% → **100.0%** | n/a |
| `RefreshTokenService` | 10.8% → **97.3%** | 0.0% → **83.3%** |
| `ClientStore` (PKCE S256) | 6.4% → **100.0%** | 0.0% → **100.0%** |
| `OAuthClientService` | 15.8% → **100.0%** | n/a |
| `AuthController` | 13.6% → **74.4%** | 6.2% → **64.8%** |
| `AuthorizationCodeRepository` | 19.1% → **100.0%** | 0.0% → **75.0%** |
| `RefreshTokenRepository` | 4.9% → **96.7%** | 0.0% → **92.9%** |
| `MyHubUserManager` | 6.2% → **10.7%** | 20.0% → 20.0% |
| `MyHubSignInManager` | 7.5% → **20.8%** | 0.0% → **33.3%** |

**Left below 100% (by design — see rails):**
- `AuthController` 74.4% — the residual is the SSO path that requires a real Identity **login cookie**
  (authenticated `/auth/authorize` → code issuance, and the stac-expired→refresh branch inside
  `CheckAuthentication`). Driving it needs a full Razor-login round-trip (antiforgery + form post); deferred
  as high-cost/low-marginal-value.
- `MyHubUserManager` / `MyHubSignInManager` — thin pass-through wrappers over ASP.NET `UserManager` /
  `SignInManager`. Their exercised methods (`FindByEmailAsync`, `CreateAsync`, `AddToRoleAsync`,
  `SignInAsync`, `SignOutAsync`) are covered via the integration flow; the rest are 1-line delegations that
  would need a fully-wired Identity stack or a mocking framework (neither present) to unit-test. Left on rails.

**Latent bug discovered (NOT fixed — test-only task):** `RefreshTokenRepository.DeleteRefreshTokens(params
RefreshTokenDto[])` calls `_context.RemoveRange` on the **DTOs** instead of the `RefreshTokenDAO` entities, so
the `>1 existing tokens` rotation branch throws `InvalidOperationException`. Not reached in normal flow
(`GetNewRefreshToken` always leaves exactly one token), but the branch is broken. Pinned by the
characterization test `GetNewRefreshToken_with_multiple_pre_existing_tokens_currently_throws_KNOWN_BUG` — fix
should mirror `DeleteRefreshToken` (load + remove the matching DAOs).
**Fixed in KAN-152:** `DeleteRefreshTokens` now loads and removes the matching DAOs; the characterization test was
replaced by `DeleteIssuedRefreshTokens_removes_every_family_of_the_user_only`.

---

## Update — Phase 1.2: Payment layer / Stripe (2026-07-14)

Covered the Stripe service + provider + controller surface. **Test code only**; no production change. The
Stripe SDK (which the services `new` directly against the global `StripeConfiguration`) is faked WITHOUT a
production seam via a test-only global `StripeConfiguration.StripeClient` wired to a recording
`HttpMessageHandler` (`FakeStripeHttp`) — asserts request SHAPES + the platform application-fee math, and
the real SDK deserializes canned responses. The provider policy hooks, `CheckoutService`, `ConnectAccountsService`
and the controllers are covered with plain interface fakes. **+98 unit tests.**

| Class | line before → after | branch after |
|---|---|---|
| `StripeProductsService` | 0% → **100%** | 61.8% |
| `StripeCustomerService` | 0% → **100%** | 100% |
| `ConnectAccountsService` | 0% → **100%** | n/a |
| `StripeAccountsController` | 0% → **100%** | 100% |
| `CheckoutService` | 17.9% → **100%** | 100% |
| `StripeProductsController` | 17.4% → **100%** | 91.2% |
| `StripeStandalonePaymentProvider` | 55.5% → **100%** | n/a |
| `StripeConnectPaymentProvider` | 37.5% → **100%** | 100% |
| `StripePaymentProviderBase` | 4.2% → **89.8%** | 65.2% |
| `StripeCheckoutController` | 27.5% → **~82%** | ~78% |

**Left below 100% (rails):**
- `StripePaymentProviderBase` 89.8% — the residual is the `checkout.session.completed` mode=payment
  line-item fetch inside `VerifyAndParseWebhook` (an HTTP round-trip whose failure path is a best-effort
  log), plus a couple of Stripe error/log-only branches. The webhook projection, checkout/fee math, refund,
  cancel, period-resolution and default-payment-method paths are covered.
- `StripeCheckoutController` ~82% — remaining is the generic `Exception` (500) catch on the content path and
  a couple of defensive log branches; the payments-gate, subscription-state routing (409/423/Ok/reconcile),
  content-price Conflict, status, and the `StripeException`→400 catches are covered.
- The direct-SDK services are covered via the global-`StripeClient` seam (test-only). No production seam was
  introduced.

No latent bugs surfaced in this area.

---

## Update — Phase 1.3: Transcode job (2026-07-14)

Covered the Hangfire transcode pipeline. **Test code only.** `VideoProcessingJob.ExecuteAsync` is driven
end-to-end with fakes (transcoder/thumbnailer/storage/repo/failure-handler) over a REAL temp filesystem +
an EF-InMemory `AppDbContext` — no ffmpeg runs. `ThumbnailGenerator` fakes its injectable `IProcessRunner`.
`ProcessRunner` (which wraps `System.Diagnostics.Process` directly) is exercised against a REAL but harmless
OS shell command (never ffmpeg), OS-conditional so it is portable across the Windows dev box and Linux CI.
**+24 unit tests.**

| Class | line before → after | branch after |
|---|---|---|
| `VideoProcessingJob` | 0% → **~96%** | ~78% |
| `ProcessRunner` | 0% → **97.1%** | 87.5% |
| `ThumbnailGenerator` | 21% → **100%** | 100% |
| `TranscodeFailureHandler` | (prior tests) **88.2%** | 75% |
| `HlsLadderTranscoder` | 42.6% → **42.6%** (unchanged) | 50% |

**Left below 100% (rails):**
- `HlsLadderTranscoder.TranscodeAsync` — its `ProbeHeightAsync`/`ProbeHasAudioAsync` steps `new` a
  `System.Diagnostics.Process` for **ffprobe** directly (no injectable seam), so the orchestration can't run
  in CI without the ffprobe binary. The pure ladder logic it delegates to (`SelectRungs`,
  `BuildHlsLadderArgs` — the audio-conditional var_stream_map fix) is already covered by `HlsLadderArgsTests`
  + `VrLadderTests`. Reaching `TranscodeAsync` would need a production seam (inject the prober) — deferred.
- `VideoProcessingJob` ~96% — residual is a couple of best-effort cleanup `catch` blocks (temp-dir /
  orphan-delete failures that are logged and swallowed).

No latent bugs surfaced in this area.

---

## Update — Phase 1.4: Email service (2026-07-14)

Covered `EmailService`. **Test code only.** The Razor engine is injectable, so a fake `IRazorViewEngine`
captures the template path + typed view model per mail type; the SMTP send is pointed at a closed local
port so `ConnectAsync` fails fast, exercising the send-failure (`catch` → `false`) path. **+6 unit tests.**

| Class | line before → after | branch after |
|---|---|---|
| `EmailService` | 0% → **89.2%** | 100% |

Each mail type (generic, account-activation, email-change, password-reset, invoice) asserts its template
selection + model (recipient, links, website, localised invoice body); a missing template asserts the
`ArgumentNullException` branch.

**Left below 100% (rail):** the ~11% residual is the on-the-wire MailKit SMTP calls
(`ConnectAsync`/`AuthenticateAsync`/`SendAsync`/`DisconnectAsync` + the `return true` success line and the
`NotSupportedException` catch). `SmtpClient` is `new`ed directly inside `SendMessageAsync` (no injectable
seam), so the successful-send path can't run without a live SMTP server. Covering it would need a production
seam (inject an `ISmtpClient`/sender) — deferred. No latent bugs surfaced.
