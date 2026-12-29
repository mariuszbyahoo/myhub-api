# Health (minimal-API health endpoints)

- **Source:** `MyHub.VideoHosting.API/Health/HealthEndpoints.cs`. These are **not** an MVC controller. They are mapped with `MapHealthChecks` in `MapMyHubHealthChecks` (`HealthEndpoints.cs:46-53`), which is called from `Program.cs:607`, and registered by `AddMyHubHealthChecks` (`HealthEndpoints.cs:31-44`, called at `Program.cs:425`).
- **Auth:** all three are `.AllowAnonymous()` (`HealthEndpoints.cs:49-51`).
- MVC conventions (`[ApiController]`, ProblemDetails, the global exception JSON) do **not** apply. The response writer is custom.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET (any method) | `/health` | anonymous | All dependency checks; stable URL for the external monitor |
| GET (any method) | `/health/ready` | anonymous | Same checks as `/health` (readiness) |
| GET (any method) | `/health/live` | anonymous | Liveness: runs **no** checks |

`MapHealthChecks` maps the path for **every HTTP method**, not only GET (standard ASP.NET Core behavior; no method filter is added in `HealthEndpoints.cs:49-51`).

## Checks

| Name (key in `checks`) | What it does | Source |
|---|---|---|
| `postgres` | `SELECT 1` through `AppDbContext`, a real query round-trip | `MyHub.VideoHosting.API/Health/PostgresHealthCheck.cs:17-23`; registered `HealthEndpoints.cs:40` |
| `r2` | HEAD-bucket against the configured R2 bucket. A **success is cached for 30 s** (the singleton check keeps the last success time). Failures are never cached | `MyHub.VideoHosting.API/Health/R2HealthCheck.cs:13,25-35`; probe `MyHub.VideoHosting.Infrastructure/Storage/R2VideoStorageProvider.cs:152-157`; registered `HealthEndpoints.cs:41-42` |
| `rabbitmq` | MassTransit bus health check: bus state and receive endpoints consuming. No extra broker connection. `MinimalFailureStatus = Unhealthy` | `MyHub.VideoHosting.API/Composition/MessagingServiceExtensions.cs:37-41` |

- **Per-check timeout:** 3 s for `postgres` and `r2` (`HealthEndpoints.cs:29,40-42`). Checks run concurrently. The timeout for `rabbitmq` is not set in code and uses the MassTransit default.
- **Failure status** for `postgres`/`r2` is `Unhealthy` (`HealthEndpoints.cs:40-42`). A thrown exception or a timeout is reported with that status.
- In the `Testing` environment the bus uses the in-memory transport (`MessagingServiceExtensions.cs:43-51`), so `rabbitmq` reflects the in-memory bus.

---

### `GET /health` and `GET /health/ready`
- **Source:** `MyHub.VideoHosting.API/Health/HealthEndpoints.cs:49` (`/health`) and `:50` (`/health/ready`). Both use `Options(_ => true)` (`:48`), i.e. every registered check.
- **Auth:** anonymous.
- **Params / Body:** none.
- **Response:** `Content-Type: application/json; charset=utf-8` (`HealthEndpoints.cs:73`). Written by `WriteCompactResponse` (`:71-80`):

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `status` | string | no | Overall `HealthStatus` **name**: `"Healthy"`, `"Degraded"` or `"Unhealthy"` (`:76`). |
  | `checks` | object (string → string) | no | Check name → status name, e.g. `{"postgres":"Healthy","rabbitmq":"Healthy","r2":"Healthy"}` (`:77`). Descriptions, exceptions and data are deliberately omitted (`:67-70`). |

  This writer uses `JsonSerializer.Serialize` with **default** options (`:79`). The property names are lower-case only because the anonymous-type members are declared lower-case.
- **Status codes:** `200` when the overall status is `Healthy`. `503` for `Degraded` **or** `Unhealthy` (`HealthEndpoints.cs:58-63`).
- **Caching:** none set in this code. `AllowCachingResponses` is not set, so the ASP.NET Core health-check middleware default applies: it writes no-cache headers (framework default, not visible in repo code).
- **Example:**
  ```http
  GET /health HTTP/1.1
  Host: api.example.com
  ```
  ```http
  HTTP/1.1 503 Service Unavailable
  Content-Type: application/json; charset=utf-8

  {"status":"Unhealthy","checks":{"postgres":"Healthy","rabbitmq":"Unhealthy","r2":"Healthy"}}
  ```

---

### `GET /health/live`
- **Source:** `MyHub.VideoHosting.API/Health/HealthEndpoints.cs:51`, `Options(_ => false)`, so no checks run.
- **Auth:** anonymous.
- **Response:** always `{"status":"Healthy","checks":{}}` with `200` while the process is serving requests.
- **Status codes:** `200`.
- **Caching:** same as above.
- **Example:**
  ```json
  {"status":"Healthy","checks":{}}
  ```

## Notes
- All three routes go through the full pipeline: forwarded headers, CORS, `UseHttpsRedirection` (`Program.cs:587`), authentication. Plain-HTTP probes from inside a container may therefore get a redirect. **[UNVERIFIED]** how HTTPS redirection behaves behind the reverse proxy for internal probes; not checked against the deploy config.
