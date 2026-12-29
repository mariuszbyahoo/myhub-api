# Mailbox (StripeEvents Mailbox Service)

> **Separate deployable.** This is not part of `MyHub.VideoHosting.API`. It is the `MyHub.StripeEvents.MailboxService` project, built by `Dockerfile.mailbox` and run as the `mailbox` container listening on HTTP port 8080 (`Dockerfile.mailbox:15-17`; `deploy/docker-compose.yml`, service `mailbox`). Traefik exposes it on its own host name `${MAILBOX_HOST}` over TLS (`deploy/render-traefik-config.sh:67-71`). It is the Stripe webhook endpoint: Stripe → mailbox (signature verified here) → RabbitMQ → every API instance.

- **Controller:** `MailboxController` (`MyHub.StripeEvents.MailboxService/Controllers/MailboxController.cs:9`)
- **Route prefix:** `""` (root) (`[Route("")]`)
- **Class-level attributes:** `[Route("")]`, `[ApiController]`. No `[Authorize]` — authenticity comes from the Stripe signature, not from a caller identity.
- **[RestrictOrigin]:** not applicable (attribute lives in the API project only).

## Host configuration (`MyHub.StripeEvents.MailboxService/Program.cs`)

| Aspect | What the code does |
|---|---|
| Framework | .NET 10 (`MyHub.StripeEvents.MailboxService.csproj`), nullable enabled |
| Controllers / JSON | `AddControllers()` with defaults (`Program.cs:54`) |
| Authentication | **None.** No authentication scheme is registered; `UseAuthorization()` is called (`:124`) but no endpoint requires authorization. |
| Host filtering | `AllowedHosts`: any other `Host` header gets `400`. Deployed: `${MAILBOX_HOST}` (Stripe, through Traefik, which keeps the header), the container name and localhost. Nothing inside the stack calls the mailbox. Without the variable only localhost is allowed (`appsettings.json`); `*` in Development only. |
| CORS | **None** (no `AddCors`/`UseCors`). Not needed for server-to-server webhooks. |
| Webhook signature validation | **Done here (KAN-172).** `StripeEdgeVerifier.Verify` (`StripeEdgeVerifier.cs`) calls Stripe.net's `EventUtility.ValidateSignature(payload, header, secret, 300, now)` (`:40`) — signature only: `t + "." + body` HMAC-SHA256, any `v1=` entry accepted (secret rotation), `v0` ignored, constant-time comparison, ±300 s timestamp tolerance. No API-version check, so a valid event is never refused because its webhook endpoint's API version differs from the SDK's. |
| Signing secret | Config key `StripeSecretWebhookSigningKey` in Production, `StripeTestWebhookSigningKey` otherwise — the same keys and rule as the API (`StripeWebhookSecret.cs`). In compose: `StripeSecretWebhookSigningKey: ${STRIPE_WEBHOOK_SIGNING_KEY}`, the same `.env` variable the api service reads (`deploy/docker-compose.yml`, `deploy/staging/docker-compose.staging.tmpl.yml`). **Missing key → fail closed:** startup Warning log (`Program.cs:111`) and every webhook answered `503` with an Error log. The service still starts, because a content-only instance (`PaymentMode=None`) has no key. |
| Body size | 256 KB (`MailboxController.MaxBodyBytes`): `[RequestSizeLimit]` plus an explicit bounded read (`MailboxController.cs:54-58`). |
| Rate limiting | In-box ASP.NET Core rate limiter on `POST /` (`[EnableRateLimiting("stripe-webhook")]`): fixed window, **120 requests per minute per source IP**, no queue, `429` on rejection (`Program.cs:94-106`, `:126`). Stripe retries a 429 like any failed delivery. |
| Forwarded headers | `UseForwardedHeaders()` with `X-Forwarded-For` / `X-Forwarded-Proto`, known networks/proxies cleared — the same trust model as the API (`Program.cs:84-91`, `:113`). The source IP used for rate limiting and logging is the client, not Traefik. |
| Messaging | MassTransit over RabbitMQ, publish-only (`Program.cs:63`). Config keys `RabbitMQ:Host`, `RabbitMQ:Username`, `RabbitMQ:Password` (`MyHub.StripeEvents.DTOs/RabbitMqConnectionSettings.cs`); in Production any missing/blank value aborts startup. |
| HTTPS | `UseHttpsRedirection()` (`Program.cs:122`). The container listens on plain HTTP behind TLS-terminating Traefik. |
| Swagger | Development only (`Program.cs:116-120`). |
| Logging | Serilog; console in Production (Warning+), console + rolling file in Development. Rejections are logged at Information with the source IP and the reason — never the body, never the `Stripe-Signature` value. |

## Summary

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/` | Stripe signature | Verify a Stripe webhook and publish it to RabbitMQ |

## Caching

None set in code.

---

### `POST /`
- **Source:** `MyHub.StripeEvents.MailboxService/Controllers/MailboxController.cs:41`
- **Headers:**

| name | required | notes |
|---|---|---|
| `Stripe-Signature` | **yes** | Verified against the signing secret. Missing → `400`. |

- **Body:** the raw Stripe event JSON, at most 256 KB, read once as bytes. After verification it must be a JSON object with string `id` and `type`; `created` (unix seconds) and `account` are read when present.
- **Behaviour:** on success publishes a `VerifiedStripeEvent` (`MyHub.StripeEvents.DTOs/VerifiedStripeEvent.cs`) via MassTransit:

| field | type | nullable | notes |
|---|---|---|---|
| `EventId` | string | no | Stripe `evt_...` id — the consumer's idempotency key |
| `Type` | string | no | Stripe event type |
| `CreatedUtc` | DateTime | no | `created` as UTC; `DateTime.MinValue` when absent |
| `Account` | string | yes | Connected account (Connect); null otherwise |
| `PayloadJson` | string | no | The verified body, verbatim |

  The message is published (fan-out), so every API instance on the broker receives it and keeps only events for its own deploy (Connect: matching connected account id; Standalone: all; None: ignored — `StripeConnectPaymentProvider.EventBelongsToThisDeploy`, `StripeStandalonePaymentProvider.EventBelongsToThisDeploy`).

  **Trust boundary:** the API consumer does **not** re-verify a `VerifiedStripeEvent`; it trusts the bus. RabbitMQ is on the compose-internal `backend` network only and port 5672 is not published to the host, in both `deploy/docker-compose.yml` (service `rabbitmq`) and the staging template.

- **Response / status codes:**
  - `200` `"Event received."` — signature verified and the event published.
  - `400` — `Stripe-Signature` missing, signature invalid or outside the 300 s tolerance, or a correctly signed body that is not a Stripe event. Nothing is published.
  - `413` — body larger than 256 KB. Nothing is published.
  - `429` — more than 120 requests in a minute from the same source IP.
  - `503` — the signing secret is not configured (fail closed). Stripe retries for up to 3 days.
  - `500` — publish failed (e.g. broker unreachable); Stripe retries per its webhook retry policy.
- **Example:**
```http
POST / HTTP/1.1
Host: mailbox.example.com
Content-Type: application/json
Stripe-Signature: t=1761210000,v1=<signature>

{ "id": "evt_example", "object": "event", "created": 1761210000, "type": "checkout.session.completed", "account": "acct_example", "data": { "object": { "id": "cs_test_example" } } }
```
```http
HTTP/1.1 200 OK
Content-Type: text/plain; charset=utf-8

Event received.
```

## Downstream: the API consumer (`StripeMessageReceiver`)

| Outcome | What happens |
|---|---|
| Processed / duplicate / other account / payments disabled | Acked. Idempotency on the verified `evt_...` id: `ProcessedStripeEvents.StripeEventId` is the primary key; claim → business writes → mark processed, released on failure (`ProcessedStripeEventRepository.cs`). |
| Unsupported event type | Acked with a Warning, no idempotency row (`StripeEventRejectedException`). |
| Unparseable payload; legacy `StripeEventDTO` with a missing/invalid signature | Acked with a Warning — **non-retryable, never dead-lettered, never e-mailed** (`StripeMessageReceiver.cs:120`, `:471`). |
| `UnprocessableBillingEventException` | Dead-lettered immediately (no retry) to `StripeMessageReceiver_error`. |
| Any other exception | Retried in memory at 5 s, 15 s, 30 s, 1 min, 2 min, 4 min (7 min 50 s, longer than the 5 min stale-claim takeover), then dead-lettered (`MessagingServiceExtensions.cs:92`, `:104`). |

- **Fault alert** (`StripeEventFaultConsumer`): on a dead-lettered event, a Critical log and an operator e-mail with the event id, type, connected account, Stripe customer id and the customer's e-mail when known. Never the raw body or the event JSON.
- **Legacy messages:** a `StripeEventDTO` still queued from before the KAN-172 deploy is verified in the consumer as before. If it sat in the queue past Stripe's 300 s tolerance it is acked as invalid, and the reconciliation job recovers the event.
- **Reconciliation** (`StripeEventReconciliationJob`, Hangfire recurring job `stripe-event-reconciliation`, hourly): lists the handled event types from the Stripe API for the last `StripeReconciliation:LookbackHours` hours (default 72; Connect: the connected account), skips events younger than 15 minutes and events with a completed idempotency record, and processes the rest through the same consumer path. Needed because the mailbox answers Stripe `200` before the consumer runs, so Stripe never retries a consumer-side failure.

## Notes for client developers

- A client app never calls this service. It is configured once in the Stripe dashboard as the webhook endpoint `https://<MAILBOX_HOST>/`.
- A `200` from the mailbox means the event was genuine and queued, not that it was processed. Processing outcome is only visible through the API's side effects (subscription dates, entitlements).
- Unsigned or forged posts are refused at the edge with `400` and never reach the bus, the error queue or the operator's mailbox.
