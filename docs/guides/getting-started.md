# Getting started

This is the shell of the MyHub developer docs. It exists to host, in one place, the C# API
reference (live now) plus the Frontend and REST references (later phases).

## Prerequisites

- .NET SDK (the repo targets `net10.0`).
- DocFX as a **local** dotnet tool — already pinned in `.config/dotnet-tools.json`. Restore it with:

  ```bash
  dotnet tool restore
  ```

## Local secrets for the API

No credentials are tracked in `appsettings.Development.json`. Set them per machine with user-secrets
(the API project has a `UserSecretsId`) or environment variables (`:` becomes `__`):

| Key | Required locally | Notes |
| --- | --- | --- |
| `ConnectionStrings:DefaultConnection` | yes | Npgsql connection string for your local Postgres, including its password. |
| `ADMIN_PASSWORD` | recommended | Seed password for `AdminEmail`. Unset on a fresh DB → a random password is generated and NOT logged (reset it via the account flow). In Production it is required when no admin exists yet. |
| `RabbitMQ:Password` | only if your broker does not use its stock credential | Falls back to the broker default outside Production. |

```bash
cd MyHub.VideoHosting.API
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=CreativeCookies;Username=<user>;Password=<password>"
dotnet user-secrets set "ADMIN_PASSWORD" "<local-admin-password>"
```

The StripeEvents mailbox service reads `RabbitMQ:Password` the same way (it has its own `UserSecretsId`).

## Build & serve

All commands run from the repo root (`MyHub.VideoHosting/`):

```bash
dotnet docfx metadata docs/docfx.json   # (re)generate the C# API YAML -> docs/api
dotnet docfx build    docs/docfx.json   # build the static site -> docs/_site
dotnet docfx serve    docs/_site        # http://localhost:8080
```

Or the one-shot form (`dotnet docfx docs/docfx.json --serve`) which runs metadata + build + serve.

## What's generated vs. committed

- **Committed (source):** `docs/docfx.json`, `docs/toc.yml`, `docs/index.md`, `docs/guides/*.md`,
  `docs/guides/toc.yml`, the per-project `<GenerateDocumentationFile>` csproj edits, and the tool manifest.
- **Git-ignored (regenerated):** `docs/api/` (API YAML metadata) and `docs/_site/` (built HTML).

## How the C# reference is produced

Each library project sets `<GenerateDocumentationFile>true</GenerateDocumentationFile>` so the compiler
emits XML doc comments. `dotnet docfx metadata` reads those across the solution's library projects and
writes YAML into `docs/api`, which the build turns into the browsable **API (C#)** section.

To improve the reference, add `///` XML doc comments (`<summary>`, `<param>`, `<returns>`) to public types
and members — they flow straight into this site on the next `docfx metadata`/`build`.
