# Web Analytics — Umami per-instance. Design decisions and milestone structure

Date: 2026-08-06. Status: design decided, ticket shapes blocked on KAN-57 (verification-only). KAN-57 is now resolved (see its Jira comment); milestone A shipped in KAN-62.

## Why Umami, and what that reason forbids

Cloudflare Web Analytics would be cheaper on every operational axis: free, no container, no database, no subdomain, and every instance is already on Cloudflare. It loses on the only axis that matters here.

MyHub is built around independence and data ownership. "Your audience data lives on your box and nobody else sees it" is a differentiator against Uscreen and Vimeo OTT.

That reason imposes a constraint the original brief did not state:

**Nothing in this feature may call home.** No central instance registry, no shared Umami with a website per customer, no vendor account holding every customer's audience. The tempting shortcut at instance five is one Umami serving all of them — that would destroy the entire reason for building it. Write it down now.

## Decisions that deviate from the original brief

**Default mode is `None`, not `Umami`.** Precedent: KAN-37. Cooling-off shipped defaulting to `DelayedAccess` and had to be flipped to opt-in before the promotion could go out. A default that silently changes behaviour on every instance is wrong, and an analytics beacon is privacy-relevant on top. Provisioning sets `Umami` explicitly.

**`TrackServerEventAsync` is cut from the interface.** A method that exists and does nothing is a trap — someone calls it, assumes events land, nothing does. Add it when a caller exists.

**`RequiresConsent` is provider-default OR per-instance override.** Umami being cookieless supports the no-consent argument, but that is a legal conclusion and MyHub is sold to third parties whose DPA or counsel may disagree. One boolean stops us owning someone else's compliance decision.

**`stats.<domain>` goes behind the Cloudflare proxy**, with a caveat the brief missed entirely: Umami geolocates from the client IP, and behind the proxy every request arrives from a Cloudflare edge address. Unless Umami is configured to trust `CF-Connecting-IP` / `X-Forwarded-For`, analytics will report that 100% of the audience is in a Cloudflare data centre. Same class of bug as the API's `ForwardedHeaders` forward-limit. This is an explicit acceptance criterion, not a footnote.

**Separate database AND separate role.** `umami` database owned by an `umami` role with no rights on the MyHub database. On 2026-08-06 the dev box cost twenty minutes because it holds two databases and we queried the wrong one. A shared role also means a customer `pg_dump` silently includes analytics, or silently misses it.

**Cloudflare token needs `Zone:Zone:Read` as well as `Zone:DNS:Edit`** — resolving zone_id by name requires it. Learned the hard way in KAN-50; the "Edit zone DNS" template grants both.

**Wildcard TLS via DNS-01 is only possible because of KAN-50**, which switched Traefik off TLS-ALPN-01 on 2026-08-06. Any TLS ticket names KAN-50 as its prerequisite.

**Any Traefik change needs `docker compose up -d --force-recreate traefik` in its acceptance criteria.** The deploy job rolls out api/mailbox/clientapp and never touches Traefik. A Traefik change without that step ships inert and passes review.

## The open structural question (KAN-57) — RESOLVED

The brief assumed server-side injection into a Razor-produced HTML shell. That shell does not exist: `clientapp` is a separate compose service serving a Create React App build served by nginx, and the API's Razor pages are the Identity/login area only. KAN-57 confirmed on dev: the served `index.html` is a build artifact, nothing templates it at container start, and there is no CSP anywhere.

The mechanism is the one already in the codebase: `GET /Settings/public`. Anonymous, fetched by the SPA at boot, already the per-instance config channel. It now carries `webAnalytics { mode, host, websiteId, requiresConsent, enabled }` (KAN-62); the SPA injects the tag at runtime when enabled (milestone B). No rebuild per instance, runtime-changeable from the admin panel.

Cost of that choice: the `IWebAnalyticsProvider` C# abstraction evaporates, because the snippet is no longer emitted server-side. The provider strategy, if ever needed for GA4, moves to TypeScript; C# keeps only the config model and validation (shipped in KAN-62). CSP consequence: none today; if a CSP is ever added it must allow `stats.<domain>` in `script-src`, because a client-injected tag cannot carry a server nonce.

## Milestone structure

### A — Config plane (2 tickets, ship immediately, inert by default) — A1 SHIPPED (KAN-62)
- **A1** (KAN-62) settings model + validation + `/Settings/public` exposure. Default `None`. `Enabled` = mode is Umami AND host set AND websiteId set. Unit tests. Backend only.
- **A2** (KAN-63) admin UI: mode selector + host + websiteId, with format validation. Frontend.

Ships safe because the default is `None` and the beacon does not exist yet.

### B — Beacon (1 ticket, KAN-65) — shape decided by KAN-57
- **B1** (KAN-65) runtime injection in the SPA from `/Settings/public`, gated on `Enabled`. Test asserts the script tag is present if and only if Enabled. Static-served → TS strategy driven by public config; no C#, no Razor.

Testable against Umami Cloud or a hand-stood Umami. Does not wait on milestone C.

### C — Umami on an instance (3 tickets, all manually runnable, no automation required)
- **C1** umami service in the compose template, `umami` database and `umami` role on the instance Postgres, healthcheck. Note backup implications.
- **C2** Traefik route for `stats.<domain>`; `/script.js` and `/api/send` public, dashboard restricted; wildcard TLS via DNS-01 (prereq KAN-50); `--force-recreate traefik` in the AC.
- **C3** proxy correctness: `stats.<domain>` orange-clouded AND Umami trusting `CF-Connecting-IP`. AC: a test visit from a known country geolocates to that country, not to a Cloudflare data centre.

C3 has no counterpart in the original brief and is the most likely silent failure in the whole feature.

### D — Toward zero-touch (2 tickets, sequenced by need, not ambition)
- **D1** `ensure-dns-record`: idempotent callable unit against the Cloudflare API (`Zone:DNS:Edit` + `Zone:Zone:Read`). Runnable standalone from a shell today, used manually during C2. Reuses the exact token scope already in play for Traefik DNS-01. Document the caveat: zero-touch DNS only works for zones our token controls; foreign client zones get the required records emitted as output for manual entry.
- **D2** `provision-umami-site`: wait healthy → authenticate → `GET /api/websites` (idempotency check) → `POST` if absent → write config back into instance settings. Distinct `UMAMI_ADMIN_PASSWORD`, never MyHub's `ADMIN_PASSWORD` — conflating them means one rotation breaks two systems.

**D2 is deferred until instance #2 exists.** Written as a script with a documented contract, it doubles as the manual runbook today and becomes the automation later.

### E — End to end (1 ticket, after D2)
Fresh bring-up produces a live beacon; re-running provisioning changes nothing. Epic is done when this is green.

## Dependencies

A1 → A2. A1 → B1. B1's shape settled by KAN-57. C1 → C2 → C3. D1 used by C2. D2 needs C3 + A1. E needs all of the above.

## Deliberately out of scope

No dashboards inside MyHub. No server-side event forwarding. No video or watch-time analytics. GA4 and Plausible are reserved enum slots with no registered provider.
