# MyHub

MyHub is a video website that a creator runs under their own name: they upload films, decide which are free, which
need a subscription and which are bought one at a time, and viewers watch them in the browser. It is installed once
per creator, on their own server, domain and Stripe account, so no shared platform sits between them and their audience.

**Live instance:** https://myhub.com.pl
**This repository:** the backend (API, webhook receiver, media worker).
**Web client:** https://github.com/mariuszbyahoo/myhub-client

| Home | Library |
| --- | --- |
| ![Home page](docs/screenshots/home.png) | ![Library page](docs/screenshots/library.png) |

## Features

**Accounts and security**
- Its own OAuth2 authorization server (Authorization Code with PKCE); tokens travel in HttpOnly cookies.
- Refresh-token rotation with reuse detection, e-mail confirmation, password reset, TOTP two-factor with recovery codes.
- Rate limits per IP and per e-mail, account lockout alerts, a disposable e-mail domain blocklist.
- Admin, creator and subscriber roles.

**Video**
- Upload straight from the browser to Cloudflare R2 through presigned URLs, with admission checks before a URL is issued.
- ffmpeg transcoding to an adaptive HLS ladder up to 2160p, without upscaling; a separate ladder for VR.
- Playback URLs signed with HMAC and checked by a Cloudflare Worker.

**Payments**
- Free films, subscriptions and one-time purchases of a film or a collection, through Stripe.
- Three modes: payments off, the owner's own Stripe account, or Stripe Connect with a platform fee.
- Optional delayed access for the EU cooling-off period, PDF invoices, webhook reconciliation.

**Library and site**
- Collections, featured and related films, watchlist, resume where you left off, view counts, likes.
- Comments with optional OpenAI moderation and a report queue for the admin.
- A page builder with 26 block types; public pages rendered on the server.
- Per-instance branding, English and Polish interface, announcements, entry notice, optional Umami analytics.

## Stack

- **Backend:** .NET 10, ASP.NET Core, Entity Framework Core, PostgreSQL 16, ASP.NET Identity, MassTransit with RabbitMQ,
  Hangfire, ffmpeg, Stripe.net, MailKit, Serilog.
- **Client:** React 18, MUI, React Router, i18next, hls.js.
- **Edge and storage:** Cloudflare R2 and Workers.
- **Tests:** xUnit, Testcontainers, Jest, React Testing Library, Playwright.

## Architecture

```mermaid
flowchart LR
    browser([Browser])
    subgraph client[myhub-client]
        spa[React app served by nginx]
    end
    subgraph backend[myhub-api]
        api[ASP.NET Core API<br/>OAuth2 server, public pages]
        jobs[Hangfire jobs<br/>ffmpeg transcoding]
        mailbox[Stripe webhook mailbox]
        worker[Media delivery Worker]
    end
    db[(PostgreSQL)]
    mq[[RabbitMQ]]
    r2[(Cloudflare R2)]
    stripe[Stripe]
    openai[OpenAI moderation]

    browser -- loads --> spa
    browser -- JSON, HttpOnly cookies --> api
    browser -- presigned upload --> r2
    browser -- signed HLS URL --> worker
    worker --> r2
    api --> db
    api --> jobs
    jobs --> r2
    api --> stripe
    stripe -- webhooks --> mailbox
    mailbox -- verified events --> mq
    mq --> api
    api -. optional .-> openai
```

The code is a layered monolith: `API -> Services -> Contracts <- {DAL, Infrastructure}`. More in
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Some documents under `docs/` mention deployment files that are not part
of this repository. `deploy/docker-compose.yml` and `deploy/.env.example` are kept as a reference for the services and
settings; they are not a ready-to-run deployment.

## Run it locally

You need the .NET 10 SDK, Docker and, for the client, Node 20.

```bash
docker run -d --name myhub-pg -p 127.0.0.1:5432:5432 -e POSTGRES_PASSWORD=<db-password> postgres:16
docker run -d --name myhub-mq -p 127.0.0.1:5672:5672 rabbitmq:3-management

# from the root of this repository
JWTSecretKey="<random string, at least 32 bytes>" \
ASPNETCORE_ENVIRONMENT=Development \
ADMIN_PASSWORD="<local admin password>" \
ConnectionStrings__DefaultConnection="Host=localhost;Port=5432;Database=CreativeCookies;Username=postgres;Password=<db-password>" \
ASPNETCORE_URLS="https://localhost:7034;http://localhost:5201" \
dotnet run --project MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj --no-launch-profile
```

The API creates the database and seeds the roles, the admin account (`admin@example.com` in
`appsettings.Development.json`) and the default pages. To sign in from the web client, register it once:

```bash
docker exec -i myhub-pg psql -U postgres -d CreativeCookies <<'SQL'
INSERT INTO "OAuthClients" ("Id","ClientSecret","RedirectUri")
VALUES ('69DCAEA4-BCE1-ED11-AFDD-00155D57C190', '', 'https://localhost:44495/sign-in-landing');
SQL
```

Then start [the client](https://github.com/mariuszbyahoo/myhub-client) with `npm ci && npm start`; it serves
https://localhost:44495.

**What was checked on a clean copy (macOS, Docker):** the API starts and migrates the database; `/health/live`,
`/version`, `/Settings/public` and `/pages/showcase` answer 200; the authorization endpoint redirects the registered
client to its login page; the client dev server serves the app and the API accepts its origin.

**Not covered by these steps:** uploading and playback need Cloudflare R2 (without it `/health` reports unhealthy),
payments need Stripe keys, and registration e-mails need an SMTP server. More local settings are listed in
[e2e/README.md](e2e/README.md).

## Tests

| Suite | Tests | Line coverage |
| --- | --- | --- |
| Unit | 2,975 passed | 70.8 % |
| Integration (needs Docker) | 526 passed | |
| Both merged | | 88.6 % (10,284 of 11,613 lines) |

```bash
dotnet test MyHub.VideoHosting.Tests
dotnet test MyHub.VideoHosting.IntegrationTests
```

The client's numbers are in its own repository.

## Status and limits

- A working product published as a portfolio project. It is deploy-per-customer: there is no multi-tenancy.
- Deployment and provisioning tooling is not included.
- Comments are on by default and moderation fails open: without an OpenAI key, or when OpenAI calls fail, comments
  are posted unmoderated. Blocked comments are only logged, without their text. Users can report comments to the
  admin, but there is no reporting to authorities and no evidence preservation. Review your legal duties before you
  leave comments on.
- The OpenAPI document (`/swagger/v1/swagger.json`) currently fails to generate because of a duplicated route.

## Author

Mariusz Budzisz, [linkedin.com/in/mbudzisz](https://www.linkedin.com/in/mbudzisz)

Project site: [promo.myhub.com.pl](https://promo.myhub.com.pl). Paid installation is available; the software itself is free.

## License

[MIT](LICENSE). Third-party files keep their own licences, among them the Glacial Indifference font
(SIL Open Font License 1.1) and the disposable e-mail domain list (CC0).

## AI training / text and data mining

Rights to use this repository for text and data mining and AI model training
are reserved. See [NOTICE](./NOTICE).
