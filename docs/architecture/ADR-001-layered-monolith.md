# ADR-001 — Layered monolith, made consistent (Option A)

| | |
| --- | --- |
| **Status** | Accepted |
| **Decided** | 2026-10-27 (Mariusz), epic KAN-177 "Architecture A" |
| **Written** | 2026-11-03, KAN-190 (A0) |
| **Supersedes** | — |
| **Enforced by** | Architecture tests + allow-list (A3 / KAN-193, see §6) |

This is the reference for every Phase A ticket (A1–A8) and for any worker adding backend code.
When code and this ADR disagree, either the code is on the allow-list (§6) or it is a bug.

---

## 1. Context — what the code looks like today

Every claim below cites the file it was read from on `dev` at `c3c7216`. The audit plan referenced by
the epic (`claude/plan-v2-audit-architecture-2026-10-27.md`) is not checked into this repository, so
the citations point at the code itself.

### 1.1 The real project graph

`ProjectReference`s, as declared in the `.csproj` files:

| Project | References (projects) | Source |
| --- | --- | --- |
| `VideoHosting.API` | DAL.Config, Domain, DTOs, Infrastructure, Services, `MyHub.Hosting` | `MyHub.VideoHosting.API.csproj:56-61` |
| `VideoHosting.Services` | Contracts, **DAL**, **Domain**, DTOs | `MyHub.VideoHosting.Services.csproj:44-47` |
| `VideoHosting.Domain` | Contracts, **DAL**, DTOs | `MyHub.VideoHosting.Domain.csproj:17-19` |
| `VideoHosting.Infrastructure` | Contracts, StripeEvents.DTOs | `MyHub.VideoHosting.Infrastructure.csproj:27-28` |
| `VideoHosting.DAL.Config` | DAL | `MyHub.VideoHosting.DAL.Config.csproj:20` |
| `VideoHosting.DAL` | Contracts, DTOs | `MyHub.VideoHosting.DAL.csproj:29-30` |
| `VideoHosting.Contracts` | DTOs | `MyHub.VideoHosting.Contracts.csproj:26` |
| `VideoHosting.DTOs` | — | `MyHub.VideoHosting.DTOs.csproj` |
| `VideoHosting.Extensions` | — (and nothing references it) | `MyHub.VideoHosting.Extensions.csproj` |
| `MyHub.Hosting` | — | `MyHub.Hosting.csproj` |
| `StripeEvents.MailboxService` | StripeEvents.DTOs, `MyHub.Hosting` | `MyHub.StripeEvents.MailboxService.csproj:24-25` |
| `StripeEvents.DTOs` | — | `MyHub.StripeEvents.DTOs.csproj` |

So the shape is roughly `API → Services → Contracts ← {DAL, Infrastructure}`, but with three edges
that cut through it: **Services → DAL**, **Services → Domain**, **Domain → DAL**.

### 1.2 `Domain` has no domain model and points the wrong way

`Domain` contains exactly two types:

- `Domain/BackgroundWorkers/TokenCleanupWorker.cs` — a `BackgroundService` (registered at
  `API/Program.cs:421`). It is infrastructure/scheduling code, not domain logic.
- `Domain/OAuth/AuthCodeGenerator.cs` — a static random-code generator, used by
  `Services/OAuth/AuthorizationCodeService.cs:19` (hence Services → Domain, `AuthorizationCodeService.cs:3`).

It references `DAL` (`Domain.csproj:18`) although no source file in it imports a DAL namespace — an
inverted, unused dependency (already flagged as trap 12 in [ARCHITECTURE.md](../ARCHITECTURE.md)).
It also pins `Microsoft.Extensions.Hosting.Abstractions` 3.1.8 (`Domain.csproj:13`).

### 1.3 Services reach into DAL

`Services.csproj:45` references DAL, and the code uses it:

- `Services/PageService.cs:6-7,26,32` and `Services/SettingsService.cs:4-5` take `AppDbContext`
  and DAOs directly.
- `Services/Processing/TranscodeFailureHandler.cs:5-6` and `Services/Processing/UploadValidator.cs:3`
  use DAL repositories/DAOs.
- `Services/IdP/MyHubSignInManager.cs:2`, `Services/IdP/MyHubUserManager.cs:3` use the Identity user
  type, which lives in DAL (`DAL/Contexts/AppDbContext.cs:20` — `IdentityDbContext<MyHubUser>`).

### 1.4 Controllers inject `AppDbContext`

- `API/Controllers/PlaybackController.cs:26,31`
- `API/Controllers/ProcessingController.cs:30,37`
- `API/Controllers/ProfileController.cs:29,31`

Outside controllers, API code also resolves `AppDbContext` directly:
`API/BackgroundJobs/VideoProcessingJob.cs:164,249`, `API/BackgroundJobs/ThumbnailBackfillService.cs:52,70`,
`API/Health/PostgresHealthCheck.cs:13,15`.

### 1.5 Orphan `Extensions`

`MyHub.VideoHosting.Extensions` holds one helper (`ControllerBaseExtensions.SeeOther`,
`Extensions/ControllerBaseExtensions.cs:7`). It is not in `MyHub.VideoHosting.sln` and no
project references it. It pins `Microsoft.AspNetCore.Mvc.Core` 2.2.5 (`Extensions.csproj:10`).

> **Status (KAN-192):** resolved. The project was deleted. The same ticket removed the unused
> `RestrictOriginAttribute`, the unused `ConnectionStrings:AppDbContextConnection` key and the unused
> `Newtonsoft.Json` reference in DTOs. It also moved the Stripe key wrappers out of the misleading
> `Infrastructure/Azure/Wrappers` folder into `Infrastructure/Stripe` (namespace
> `MyHub.VideoHosting.Infrastructure.Stripe`).

### 1.6 The package line is behind the framework

Every project targets `net10.0`, but the ASP.NET / EF stack is on 7.x and some abstractions on 2.2.0:

- EF Core 7.0.20 + Npgsql 7.0.18 — `DAL.csproj:13-25`, `API.csproj:33-40`; `Microsoft.EntityFrameworkCore.InMemory` 7.0.20 in `Tests.csproj:14`.
- Identity 7.0.x — `API.csproj:29-30`, `DAL.Config.csproj:16`, `Contracts.csproj:16`.
- JwtBearer 7.0.5, OpenApi 7.0.0 / 7.0.11 — `API.csproj:28,32`, `MailboxService.csproj:15`.
- 2.2.0 abstractions — `Microsoft.AspNetCore.Identity` 2.2.0 (`Contracts.csproj:14`, `Services.csproj:23`),
  `Microsoft.AspNetCore.Authentication.Abstractions` 2.2.0 (`Contracts.csproj:13`, `DTOs.csproj:13`).

> **Status (KAN-191):** resolved. All versions now live in `Directory.Packages.props` (central package
> management) on the .NET 10 line; the 2.2.0 abstractions (and `Mvc.Core` 2.2.5 in Extensions) were
> replaced by `<FrameworkReference Include="Microsoft.AspNetCore.App" />`.

### 1.7 Convention drift (relevant to §5)

- Role string literals instead of a policy: e.g. `Roles = "admin,ADMIN"` at
  `API/Controllers/BlobsController.cs:108,122,144`, `Roles = "Admin,admin,ADMIN"` at
  `API/Controllers/MerchantController.cs:12`, `Roles = "admin,ADMIN,creator,CREATOR"` at
  `API/Controllers/ProcessingController.cs:65,158,198,255,302`, local `const string AdminRoles` at
  `API/Controllers/FeaturedController.cs:24`. The target pattern already exists:
  `Contracts/Authorization/RoleNames.cs:17` (`AdminPolicy`) used by e.g.
  `API/Controllers/AdminPagesController.cs:32`.
- Sync-over-async in startup seeding: `DAL.Config/DALExtensions.cs:104,118,120,131-147,201,218-261`.
- Catch blocks that only `Console.WriteLine`: `DAL.Config/DALExtensions.cs:108,239,269,291`,
  `API/Program.cs:205`.
- Configuration read through raw `IConfiguration` in services rather than `IOptions<T>`: e.g.
  `Services/ContentModeration/OpenAIModerationService.cs:57`, `Services/DeoVRService.cs:39`,
  `Services/OAuth/AccessTokenService.cs:23`.
- Provider adapters living in Services: OpenAI HTTP clients at
  `Services/OpenAI/OpenAIRetryingSender.cs:45`, `Services/ContentModeration/OpenAIModerationService.cs:63`,
  `Services/Translation/OpenAITranslationService.cs`; SMTP in the API at `API/Helpers/EmailService.cs`.

---

## 2. Decision — Option A: a layered monolith with enforced rules

Keep one deployable API plus the separate mailbox service. Keep the N-tier layering. Make it
**consistent** and **test-enforced**, instead of restructuring it.

### 2.1 Target dependency rule

```
                 ┌──────────────┐
                 │     API      │  composition root
                 └──┬───┬───┬───┘
                    │   │   │
          ┌─────────┘   │   └───────────────┐
          ▼             ▼                   ▼
     ┌─────────┐   ┌──────────┐     ┌────────────────┐
     │Services │──▶│Contracts │◀────│DAL / Infra-    │
     └─────────┘   └────┬─────┘     │structure       │
                        ▼           └────────────────┘
                     ┌──────┐
                     │ DTOs │  leaf, shared by all
                     └──────┘
```

`API → Services → Contracts ← {DAL, Infrastructure}`. DTOs are shared by every layer.
`StripeEvents.DTOs` is shared by Infrastructure and the Mailbox service only.

The rules, from epic KAN-177:

1. **Controllers never inject `AppDbContext`.** They talk to services (via Contracts interfaces).
2. **Services depend on Contracts (+ DTOs) only.** No Services → DAL, no Services → Domain.
3. **There is no `Domain` project.** Its two types move out (see §3); the project is deleted.
4. **`DAL.Config` folds into DAL** (or into the API composition root). **The orphan `Extensions`
   project is deleted.**
5. **Packages are on the .NET 10 line.** No 7.x EF Core / Identity / JwtBearer / OpenApi, no 2.2.0
   abstractions.
6. **The rules are enforced by architecture tests** (A3). Existing violations sit on an explicit
   allow-list that each later ticket shrinks (§6).

### 2.2 Allowed references (project → may reference)

Target state. Anything not listed is forbidden.

| Project | May reference |
| --- | --- |
| `VideoHosting.API` | Services, Contracts, DTOs, DAL, Infrastructure, `MyHub.Hosting` — DAL and Infrastructure **only for DI registration / startup** (composition root), never from controllers |
| `VideoHosting.Services` | Contracts, DTOs |
| `VideoHosting.Contracts` | DTOs |
| `VideoHosting.DAL` | Contracts, DTOs |
| `VideoHosting.Infrastructure` | Contracts, DTOs, StripeEvents.DTOs |
| `VideoHosting.DTOs` | — |
| `MyHub.Hosting` | — (shared host helpers for API and Mailbox) |
| `StripeEvents.MailboxService` | StripeEvents.DTOs, `MyHub.Hosting` |
| `StripeEvents.DTOs` | — |
| `…Tests`, `…IntegrationTests` | anything |

Removed in the target state: `VideoHosting.Domain`, `VideoHosting.DAL.Config`, `VideoHosting.Extensions`.

### 2.3 Where each kind of code lives

| Kind of code | Lives in | Notes |
| --- | --- | --- |
| Controllers, filters/attributes | `API` | Thin: bind, authorize, call a service, map the result. No EF, no provider SDK calls. |
| DI wiring, startup, middleware | `API` (`Program.cs`, `API/Composition/`) | Per-layer `AddXxx()` extension methods may live in their own project (as `AddInfrastructureConfiguration` does today). |
| Application services (use cases, orchestration, business rules) | `Services` | Implement a `Contracts/Services/…` interface. Depend on repository/adapter interfaces only. |
| Service interfaces | `Contracts/Services/` | |
| Repository interfaces | `Contracts/Repositories/` | |
| Repository implementations, `AppDbContext`, DAOs, migrations, data seeders | `DAL` | The only place that touches EF Core. |
| External adapters — Stripe, Cloudflare R2, ffmpeg, OpenAI, mail (SMTP) | `Infrastructure` | Implement an interface in `Contracts/Infrastructure/…` or `Contracts/Payments/`. OpenAI clients currently in `Services/` and SMTP in `API/Helpers/` move here. |
| Hosted services (`BackgroundService`) and Hangfire job entry points | `API/BackgroundJobs/` | Thin: own the loop/schedule, open a scope, delegate to a service or repository interface. The work itself lives in Services/DAL/Infrastructure. `TokenCleanupWorker` moves here from Domain. |
| DTOs that cross a layer boundary (wire + storage shapes, settings model) | `DTOs` | Leaf project. |
| Request/response shapes used by one controller only | `API/DTOs/` | Promote to `DTOs` the moment a second layer needs them. |
| Pure policies and validation rules (no I/O) | `Contracts` | e.g. `RoleNames`, `CoolingOffPolicy`, `VideoStorageKeys`. |
| Validators that need I/O (quota lookups, DB checks) | `Services`, behind a Contracts interface | e.g. `IUploadValidator`. |
| Small stateless helpers (code generators, formatting) | the lowest layer that uses them | `AuthCodeGenerator` moves to `Services/OAuth/`. |

---

## 3. Consequences

- `Domain` disappears: `TokenCleanupWorker` → `API/BackgroundJobs/`, `AuthCodeGenerator` →
  `Services/OAuth/`.
- `DAL.Config` disappears: `AddDataAccessLayer` moves into DAL; the startup seeding orchestration
  (`MigrateAndPopulateDatabase`) moves into DAL or the API composition root. The ticket that does the
  move picks one and records it here.
- Services that today read `AppDbContext` directly (`PageService`, `SettingsService`, the processing
  and IdP services, §1.3) get repository interfaces in Contracts. The Identity user type
  (`MyHubUser`) currently living in DAL is the hard case; how Services see it is decided by the ticket
  that removes that allow-list entry, not by this ADR.
- The A1 package upgrade (7.x → 10.x) is human-reviewed because it touches EF Core migrations
  tooling. Engagement work (KAN-156) starts after A1 and A3, so it is built in the target shape.
- Phase A tickets are wide; only one repo-api worker runs while one is in flight.

---

## 4. Rejected options

**Clean Architecture (domain core, use-case layer, adapters).** There is no domain model to put at
the centre (§1.2), so it would be a large restructuring (L–XL) that buys no customer value and
collides with every in-flight branch.

**Modular monolith (vertical feature modules).** Feature boundaries (payments, playback, pages,
comments) share one `AppDbContext` and one Identity store; splitting them is an XL migration with
high merge-conflict risk and no customer-visible benefit at a deploy-per-customer scale.

Both may be revisited once the layered rules are enforced and the codebase is consistent; this ADR
does not preclude it.

---

## 5. Conventions

These apply to all new and touched code. Existing violations are tracked like layering violations.

1. **Authorization via named policies + role constants.** Use
   `[Authorize(AuthenticationSchemes = …, Policy = RoleNames.XxxPolicy)]`. No role string literals
   (`Roles = "admin,ADMIN"`) and no per-controller `const string AdminRoles`. New roles/policies are
   added to `Contracts/Authorization/RoleNames.cs` and registered once in the composition root. The
   scheme is still always named explicitly (ARCHITECTURE.md §2a).
2. **`CancellationToken` flows end to end:** action parameter → service method → repository method →
   EF/HTTP call. Hosted services pass their `stoppingToken`.
3. **Options via `IOptions<T>`** (or `IOptionsMonitor<T>`), bound and validated at startup. No raw
   `IConfiguration` lookups inside services or adapters. Existing flat env-var names keep working by
   binding them in the composition root.
4. **No sync-over-async.** No `.Result`, `.Wait()`, `.GetAwaiter().GetResult()` on tasks. Startup
   seeding is awaited (e.g. from an async `Main` or an `IHostedService.StartAsync`).
5. **No catch-all that only `Console.WriteLine`s.** Catch what you can handle; log through
   `ILogger<T>` with the exception object; rethrow or return a failure the caller sees. A deliberate
   "non-fatal, keep going" catch logs at Warning/Error with the exception and says why it is non-fatal.

---

## 6. How it is enforced

- **Architecture tests (A3)** in the unit test suite (the one CI runs) assert the reference table in
  §2.2 and rule 1 (no `AppDbContext` dependency in `API.Controllers`) against the compiled
  assemblies. Further convention checks (e.g. role string literals) may be added as tests where they
  are mechanically checkable.
- **Allow-list.** Every violation that exists when A3 lands is listed explicitly (type or project
  pair), with the ticket expected to remove it. A test fails if a **new** violation appears *and* if an
  allow-listed one has already been fixed but not removed from the list — so the list only shrinks.
- **Each A4–A8 ticket** removes its entries from the allow-list in the same PR as the fix.
- **This ADR** is updated (not replaced) when a ticket makes a placement decision it defers (§3).

### 6.1 The suite (KAN-193)

`MyHub.VideoHosting.Tests/Architecture/ArchitectureTests.cs`, run by CI with the other unit
tests. Library: **ArchUnitNET** (`TngTech.ArchUnitNET`) for type-dependency rules, plus **Mono.Cecil**
(which ArchUnitNET itself is built on) for the IL scan. ArchUnitNET was picked over NetArchTest.Rules
because NetArchTest's last release is 1.3.2 from 2021, while ArchUnitNET is actively released; both
cover the dependency rule equally well, and neither can see method calls (needed for sync-over-async),
which is why that rule reads IL directly.

| Rule id (allow-list) | What is checked | How |
| --- | --- | --- |
| `project-reference` | §2.2: every declared `ProjectReference` between non-test solution projects is in the allowed table. `Domain` and `DAL.Config` have no allowed references (removed in the target state). A new production project not classified in the test fails a separate test until it is added to §2.2. | Parses the `.sln` and `.csproj` files. Declared references, not compiled ones: the compiler drops unused references, which would hide e.g. `Domain → DAL`. |
| `controller-dbcontext` | §2.1 rule 1: no type in `MyHub.VideoHosting.API.Controllers` depends on `AppDbContext`. | ArchUnitNET `Types().That().ResideInNamespace(…).Should().NotDependOnAny(typeof(AppDbContext))`. |
| `authorize-roles` | §5.1: an `[Authorize]` on any production type or method sets `Roles` only to a value equal to a `RoleNames` constant. `"admin,ADMIN"`, per-controller `const string AdminRoles` and the like fail. | Reflection over the compiled attributes. Limitation: compiled `Roles = "admin"` is indistinguishable from `Roles = RoleNames.Admin`, so that single literal passes. |
| `sync-over-async` | §5.4: no `Task<T>.Result` / `ValueTask<T>.Result`, `Task.Wait` / `WaitAll` / `WaitAny`, or awaiter `GetResult()` in production assemblies. | IL scan with Mono.Cecil. Awaiter `GetResult()` inside an async state machine's `MoveNext` is how the compiler implements `await` and is ignored, as is the compiler-synthesised `<Main>` entry point; a hand-written `.GetAwaiter().GetResult()` *inside* an async method is therefore not detected. |

Violations are reported as the type the developer wrote (lambdas and async state machines are folded
onto their outer type), or as `Project -> Project` for `project-reference`.

### 6.2 The allow-list

`MyHub.VideoHosting.Tests/Architecture/architecture-allowlist.txt`, one line per violation:
`rule | entry | who removes it`. At KAN-193 it holds 26 entries:

- `project-reference` (8): `API → Domain`, `API → DAL.Config`, `Services → Domain`, `Services → DAL`,
  `Domain → Contracts / DAL / DTOs`, `DAL.Config → DAL` (§1.1–1.3).
- `controller-dbcontext` (3): `PlaybackController`, `ProcessingController`, `ProfileController` (§1.4).
- `authorize-roles` (12, after KAN-250 removed the `StripeOnboardingModel` Razor page): the `About`, `AboutPromos`,
  `Blobs`, `Featured`, `FilmsAccess`, `FilmsPromo`, `Merchant`, `Processing`, `Regulations`,
  `StripeAccounts`, `StripeProducts`, `Users` controllers (§1.7).
- `sync-over-async` (2): `DAL.Config.DALExtensions` (startup seeding, §1.7) and
  `Infrastructure.ProcessRunner` (`stdoutTask.Result` / `stderrTask.Result` after `WaitForExit`).

A test fails with "NEW violations" for anything not on the list (fix the code; never add lines) and with
"FIXED violations still allow-listed" for an entry that no longer occurs (delete the line in the same PR).
