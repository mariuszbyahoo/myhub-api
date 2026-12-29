# RabbitMQ messaging reliability audit

**Scope:** every RabbitMQ producer and consumer in the `MyHub.VideoHosting` repository, as of
branch `feat/KAN-97-messaging-audit` (KAN-97). Investigation only — no code, configuration or
infrastructure was changed by this document.

**Audience:** someone who knows the codebase but has never looked at the messaging setup.

## 0. How to read the findings

Messaging here is **not** hand-written `RabbitMQ.Client` code. There is no `IModel`, no
`BasicConsume`, no `BasicAck`, no `QueueDeclare` anywhere in the repository — a full-text search for
those symbols returns nothing outside prose. Everything goes through **MassTransit 8.3.0**:

| Project | Package | Line |
| --- | --- | --- |
| `MyHub.VideoHosting.API` | `MassTransit.RabbitMQ` 8.3.0 | `MyHub.VideoHosting.API/MyHub.VideoHosting.API.csproj:26` |
| `MyHub.StripeEvents.MailboxService` | `MassTransit.RabbitMQ` 8.3.0 | `MyHub.StripeEvents.MailboxService/MyHub.StripeEvents.MailboxService.csproj:14` |
| `MyHub.VideoHosting.Infrastructure` | `MassTransit` 8.3.0 (abstractions only — holds the consumer) | `MyHub.VideoHosting.Infrastructure/MyHub.VideoHosting.Infrastructure.csproj:18` |

That has one consequence that shapes this entire audit and should be stated before the tables:

> **Almost every reliability property below is a MassTransit default, not a decision recorded in this
> repository.** Where a property is "absent", it means *absent from source* — the framework still
> applies a default. Those defaults are generally safe (manual ack, durable queues, automatic
> recovery), but they are invisible, unversioned, and change with a package upgrade. Findings are
> labelled **[source]** when read directly off a file in this repo, and **[framework]** when they
> follow from MassTransit's documented default behaviour because the repo is silent. Anything that
> can only be settled by looking at the live broker is in §6 Unknowns rather than asserted here.

Out of scope, noted so the reader does not go looking: the **Hangfire** job pipeline (deferred
subscriptions, transcode, thumbnails — `MyHub.VideoHosting.API/Program.cs:229`,
`Program.cs:331`) is a Postgres-backed scheduler, not RabbitMQ, and the `workers/` directory holds
Cloudflare Workers (`workers/media-delivery`, `workers/ref-redirect`), which are HTTP, not AMQP. The
planned transcode worker referenced in KAN-97 **does not exist yet** — ffmpeg is still spawned
in-process by the API.

## 1. Inventory

### 1.1 Every producer and consumer

| # | Role | Type | File | Message |
| --- | --- | --- | --- | --- |
| P1 | Producer | `MailboxController.ReceiveStripeEvent` | `MyHub.StripeEvents.MailboxService/Controllers/MailboxController.cs:30` | `StripeEventDTO` |
| C1 | Consumer | `StripeMessageReceiver : IConsumer<StripeEventDTO>` | `MyHub.VideoHosting.Infrastructure/Stripe/StripeMessageReceiver.cs:24` | `StripeEventDTO` |

That is the complete list. **One producer, one consumer, one message type.** The message contract is
two strings — `MyHub.StripeEvents.DTOs/StripeEventDTO.cs:11-12`:

```csharp
public string StripeSignature { get; set; }
public string JsonRequestBody { get; set; }
```

Bus configuration lives in exactly two places:

- Mailbox (publish-only bus): `MyHub.StripeEvents.MailboxService/Program.cs:50-62`
- API (consume bus, with a transport swap for tests):
  `MyHub.VideoHosting.API/Composition/MessagingServiceExtensions.cs:17-49`, called from
  `MyHub.VideoHosting.API/Program.cs:410`

Under `ASPNETCORE_ENVIRONMENT=Testing` the API replaces RabbitMQ with MassTransit's **in-memory**
transport (`MessagingServiceExtensions.cs:23-33`), so the integration suite boots the real app with no
broker (`MyHub.VideoHosting.IntegrationTests/AppFixture.cs:20`), and the unit suite drives
the consumer through the MassTransit test harness
(`MyHub.VideoHosting.Tests/StripeWebhookFailLoudTests.cs:86`). Neither exercises the
RabbitMQ transport, so **no test in this repository covers any AMQP-level behaviour in this document.**

### 1.2 Queues and exchanges

No queue or exchange is declared in source. `cfg.ConfigureEndpoints(context)`
(`MessagingServiceExtensions.cs:45`, `MailboxService/Program.cs:60`) auto-declares them from the
registered consumers, using MassTransit's default endpoint-name formatter — there is no
`SetKebabCaseEndpointNameFormatter` or any other `EndpointNameFormatter` call in the repository, and
no `ReceiveEndpoint(...)` block. Names below are therefore **[framework]**-derived from the type
names; confirm against the live broker (§6, U1).

| Queue / exchange | Kind | Purpose | Producer | Consumer | Durable | Auto-delete | Arguments |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `MyHub.StripeEvents.DTOs:StripeEventDTO` | fanout exchange | Message-type exchange every `StripeEventDTO` is published to | P1 | — | yes [framework] | no [framework] | none set in source |
| `StripeMessageReceiver` | exchange + queue | The API's receive endpoint; its exchange is bound to the message-type exchange above | — | C1 | yes [framework] | no [framework] | **none** — no `x-dead-letter-exchange`, `x-dead-letter-routing-key`, `x-message-ttl`, `x-max-length`, `x-queue-type` anywhere in source |
| `StripeMessageReceiver_error` | queue | MassTransit error transport: where a message lands after the retry policy is exhausted, or immediately on `UnprocessableBillingEventException` | MassTransit | **nobody** | yes [framework] | no [framework] | none |
| `StripeMessageReceiver_skipped` | queue | MassTransit skipped/dead-letter transport: messages whose type no consumer handles | MassTransit | **nobody** | yes [framework] | no [framework] | none |

Both services connect to vhost `/` (`MessagingServiceExtensions.cs:39`,
`MailboxService/Program.cs:55`) on the same in-stack broker, so the mailbox's publish reaches the
API's queue through the fanout binding.

**Queue type is classic, not quorum.** `x-queue-type` is never set, and the broker is
`rabbitmq:3-management` running as a single container with a local volume
(`deploy/docker-compose.yml:85-94`, `deploy/staging/docker-compose.staging.tmpl.yml:30-39`). Durable
queues on a single node survive a broker restart but not loss of the `rabbitmq_data` volume.

### 1.3 Deployment topology

One broker per tenant, one tenant per VPS. `api` and `mailbox` both `depends_on: [rabbitmq]`
(`deploy/docker-compose.yml:99`, `:196`) and receive `RabbitMQ__Host`/`__Username`/`__Password` as
environment variables (`deploy/docker-compose.yml:105-107` for the API, `:200-202` for the mailbox;
staging mirrors this at `deploy/staging/docker-compose.staging.tmpl.yml:50-52` and `:96-98`). The
credentials come from `.env` (`deploy/.env.example:24-26`). `depends_on` without a healthcheck
condition only orders container **start**, not broker readiness.

`RabbitMQ:*` appears in `appsettings.Development.json` for both services
(`MyHub.VideoHosting.API/appsettings.Development.json:15-19`,
`MyHub.StripeEvents.MailboxService/appsettings.Development.json:8-12`) and in **neither**
`appsettings.json` nor `appsettings.Production.json`. Production is env-var-only — see risk R4 for
what happens when one of those vars is missing.

## 2. Producer: `MailboxController` (P1)

The mailbox is thin by design (`MailboxController.cs:12-14`): it reads the raw body and the
`Stripe-Signature` header, wraps both verbatim, publishes, and returns `200 OK`
(`MailboxController.cs:25-32`). It validates nothing and touches no database.

1. **Publish call.** `await _publishEndpoint.Publish(eventRequestDTO)` — `MailboxController.cs:30`.
   `IPublishEndpoint` is scoped per request; the underlying connection/channel is bus-owned.
2. **Publisher confirms.** Not configured in source. MassTransit's RabbitMQ host enables publisher
   confirmation by default **[framework]**, which means the `await` on line 30 does not return until
   the broker has confirmed the message — so a `Publish` that returns successfully implies the broker
   accepted it. Not verifiable from this repo (§6, U2).
3. **Failure path.** There is no `try`/`catch` around the publish. If it throws, the action throws,
   ASP.NET returns 5xx, and Stripe retries the webhook on its own schedule. This is the correct
   shape — the HTTP status is the ack.
4. **The ack boundary.** Line 32 returns `Ok("Event received.")` immediately after the publish. From
   that moment **the broker, not Stripe, owns redelivery** — Stripe considers the event delivered and
   will not resend it. This is stated explicitly in the consumer's header comment
   (`StripeMessageReceiver.cs:44-45`) and is the single most important fact in this audit: any message
   lost between line 30 and a successful consume is lost permanently, with no upstream retry.
5. **No outbox.** No `UseInMemoryOutbox`, no `AddEntityFrameworkOutbox` anywhere in the repository.
   The mailbox has no database, so there is nothing to be transactionally consistent with — for this
   producer the absence is correct, not a gap.
6. **Missing signature is not rejected.** `Request.Headers["Stripe-Signature"]` assigned to a
   `string` (`MailboxController.cs:26`) yields `null` when the header is absent; the DTO is published
   anyway and fails signature verification downstream in the consumer
   (`StripeMessageReceiver.cs:74`), which routes it through the generic catch and into the retry
   policy. An unauthenticated caller can therefore enqueue messages that consume four retry
   attempts each before dead-lettering. The endpoint is internet-facing via Traefik
   (`deploy/docker-compose.yml:204-208`) with no authentication in front of it.

## 3. Consumer: `StripeMessageReceiver` (C1)

Entry point `Consume(ConsumeContext<StripeEventDTO>)` — `StripeMessageReceiver.cs:55`. The file's
header comment (`:40-54`) documents an intended ack policy; the findings below record what the code
and configuration actually produce.

### 3.1 Acknowledgement mode

**Manual, acked after the work completes [framework].** MassTransit's RabbitMQ receive transport
consumes with `autoAck: false` and sends `BasicAck` only after the consume pipe — retry filter
included — completes without a fault. Nothing in this repo sets or overrides it; there is no
`ConsumeContext` ack manipulation in `StripeMessageReceiver.cs`. The practical consequence is correct:
returning normally from line 399 acks; letting an exception escape (`:386`, `:396`) does not.

### 3.2 Prefetch count

**Not set anywhere in source.** `PrefetchCount` does not appear in any `.cs` or config file. The
framework applies its own transport default **[framework]**; the effective number is not determinable
from source (§6, U3). Practical effect: the API may hold several unacked Stripe events concurrently,
each of which can take a Stripe API round-trip (`StripeMessageReceiver.cs:115`,
`:289`, `:294-295`) plus PDF generation and an SMTP send (`:448-450`).

`ConcurrentMessageLimit` is likewise never set, so consumer concurrency is bounded only by that same
default.

### 3.3 Queue and exchange declarations

Covered in §1.2. Summary for this consumer: durable queue, no auto-delete, **no arguments at all** —
no DLX, no DLRK, no TTL, no max-length, no quorum type.

The word "dead-letter" appears repeatedly in the consumer's comments (`StripeMessageReceiver.cs:50`,
`:129`, `:136`, `:184`, `:201`, `:307`, `:383`; also
`MyHub.VideoHosting.Infrastructure/Stripe/UnprocessableBillingEventException.cs:9`) and it
does **not** mean RabbitMQ's DLX mechanism. It means MassTransit's **error transport**: the framework
catches the fault itself and moves the message to `StripeMessageReceiver_error` in application code.
A reader auditing the broker for a `x-dead-letter-exchange` argument will find none and should not
conclude that failures are being discarded — but equally, an operator who flushes or ignores the
`_error` queue is discarding real payment events.

### 3.4 Retry behaviour

`ConfigureRetry` — `MessagingServiceExtensions.cs:59-66`, applied to both transports (`:30`, `:44`):

```csharp
r.Ignore<UnprocessableBillingEventException>();                                    // :63
r.Exponential(4, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(15)); // :64
```

- **Attempt cap: yes — 4 retries** (5 deliveries total) for transient faults.
- **`UnprocessableBillingEventException` bypasses retry entirely** (`:63`) and faults on the first
  attempt, which is the intent: the five `throw new UnprocessableBillingEventException(...)` sites
  (`StripeMessageReceiver.cs:128`, `:135`, `:183`, `:200`, `:306`) all describe states a retry would
  re-derive identically.
- **After the cap: the message is faulted to `StripeMessageReceiver_error`.** Not requeued, not
  discarded, not infinitely redelivered.
- **This is an *in-process* retry, not a redelivery.** `UseMessageRetry` retries inside the consume
  pipe while the original delivery stays unacked; the message is never returned to the queue between
  attempts. Consequences: (a) the retry delay is held on a prefetch slot, (b) a process restart
  mid-retry abandons the in-memory attempt and the broker redelivers from attempt zero, (c) the
  elapsed retry time counts against the 30-minute ack timeout (§3.8).
- **No delayed redelivery.** `UseDelayedRedelivery`/`UseScheduledRedelivery` appear nowhere, so there
  is no second-tier retry over minutes or hours — appropriate, since that would need the
  `rabbitmq_delayed_message_exchange` plugin, which the stock `rabbitmq:3-management` image
  (`deploy/docker-compose.yml:86`) does not ship.
- **No `Fault<StripeEventDTO>` consumer and no consumer on `_error`.** Faulted payment events sit in
  `StripeMessageReceiver_error` until a human looks. Nothing alerts.

### 3.5 Idempotency

**No deduplication key exists.** This is the most significant structural gap.

- The message carries no identifier: `StripeEventDTO` is two strings
  (`MyHub.StripeEvents.DTOs/StripeEventDTO.cs:11-12`).
- The Stripe event id is **never extracted, never compared, never persisted** — a repository-wide
  search for `StripeEventId`, `ProcessedEvent`, `IdempotencyKey` and `MessageId` returns no matches in
  any `.cs` file. The consumer reads `evt.AccountId`, `evt.RawType`, `evt.CustomerId`,
  `evt.PaymentReference` and so on from the parsed webhook (`StripeMessageReceiver.cs:74-76`), but
  never the event id.
- There is no inbox/outbox pattern and no MassTransit message deduplication.

Instead, idempotency is **state-based and per-branch** — each handler branch re-derives whether its
effect already happened:

| Branch | Guard | Line |
| --- | --- | --- |
| One-time entitlement | Skips if a non-withdrawn entitlement already covers the same `TargetType`/`TargetId` | `:210-218` |
| Cooling-off subscription order | Skips if the buyer already has a Hangfire job id **and** both subscription dates match exactly | `:279-286` |
| Subscription renewal | Treats a 0-row update as a benign redelivery and logs instead of faulting | `:150-153` |
| Product upserted / deleted | `UpsertSubscriptionPlan` / `DeleteSubscriptionPlan` are naturally idempotent | `:83`, `:92` |
| Connect account updated | `EnsureSaved` is naturally idempotent by name | `:100` |
| Payment refunded | Writes a fixed "expired" date range; re-applying is harmless | `:359` |

These guards are deliberate and well-commented. But they are **six independent hand-rolled checks
rather than one gate**, and two of them have real duplicate-side-effect windows:

- **Invoice e-mail is not guarded at all.** `ProcessInvoice` (`:422-454`) generates a PDF and sends an
  e-mail (`:448-450`) with no check for whether this event already produced one. On the renewal path
  it runs *after* `ChangeSubscriptionDatesUTC` (`:140-145`), so a redelivery whose date write is a
  no-op still reaches the invoice call — the 0-row "idempotent redelivery" log at `:153` is written
  *after* the duplicate invoice has already been e-mailed. **A redelivered renewal e-mails the
  customer a second invoice.**
- **The cooling-off guard depends on exact date equality** (`:282-283`) against dates computed from
  `DateTime.UtcNow` at consume time (`:266`, `:271-272`). Both derive from "beginning of tomorrow"
  UTC, so they are stable within a UTC day — but a retry or redelivery that crosses midnight UTC
  computes a different `subscriptionStartDate`, fails the equality check, and re-runs the whole
  branch: a **second** deferred Hangfire subscription is scheduled (`:336`), the dates are
  overwritten, and a duplicate invoice is e-mailed (`:342`). The retry policy's own delays are
  minutes, not hours, so this needs a broker-level redelivery (restart, ack timeout, manual requeue
  from `_error`) landing across the UTC day boundary.

### 3.6 Exception handling inside the handler

Two catches at the top level (`StripeMessageReceiver.cs:380-397`), both of which **rethrow**:

| Catch | Line | Behaviour | Net AMQP effect |
| --- | --- | --- | --- |
| `UnprocessableBillingEventException` | `:380-387` | Logs at Error, `throw;` | Retry filter ignores the type → faulted to `_error` on first attempt; no requeue |
| `Exception` | `:388-397` | Logs at Error, `throw;` | Retried 4× in-process, then faulted to `_error`; no requeue |

Neither swallows. The comments at `:391-394` record that the generic catch *used* to log-and-return,
which acked the message and permanently lost the event — money taken, access never granted. That
regression is covered by unit tests (`MyHub.VideoHosting.Tests/StripeWebhookFailLoudTests.cs`,
harness at `:86`), though only over the in-memory transport.

**Neither path ever nacks with requeue**, which is correct here: an immediate requeue on a poison
message is the classic infinite-redelivery loop.

Two deliberate, narrowly scoped swallows remain, both around invoice generation and both documented:

- `:141-149` (renewal path) — catch, log at Error, continue.
- `:339-350` (cooling-off path) — catch, log at Error, continue. The comment at `:346-348` gives the
  reason: the access grant already succeeded, so retrying the whole billing event over a failed
  PDF/e-mail would re-run the billing path for a non-billing failure.

The reasoning is sound, but the consequence is worth stating plainly: **a failed invoice e-mail is
invisible outside the logs.** There is no retry, no queue, no flag on the user row — the message acks
and the customer never receives their invoice. For an EU merchant this is a compliance artefact, not
a nicety.

One more ack-shaped behaviour, by design: an event belonging to another Stripe account
(`:374-377`), an event received while payments are disabled (`:65-69`), or a recognised no-op type
(`:363-368`) all return normally and ack. That is correct for a fan-out topology — but note it means
**a misconfigured `PaymentMode`/connect-account id silently and permanently discards live payment
events** with an Information-level log line and nothing else.

### 3.7 Connection and channel lifetime

**Long-lived, with automatic recovery [framework].** Both buses are registered as singletons through
`AddMassTransit` (`MessagingServiceExtensions.cs:19`, `MailboxService/Program.cs:50`) and started by
MassTransit's hosted service. MassTransit runs its own supervisor/reconnect loop over the AMQP
connection and re-declares topology on reconnect; nothing in this repository configures, disables or
tunes it, and there is no `UseKillSwitch` or circuit breaker.

The consumer resolves a fresh DI scope per message (`StripeMessageReceiver.cs:62`,
`:426`, `:442`), so no scoped service outlives a delivery.

Startup ordering is worth a note: `depends_on: [rabbitmq]` (`deploy/docker-compose.yml:99`, `:196`)
waits for the container, not for the broker to accept connections. MassTransit retries the initial
connect rather than crashing, so this is tolerable — but it means a broker that never comes up
produces a **running, healthy-looking API that consumes nothing**.

### 3.8 Handlers exceeding the 30-minute ack timeout

RabbitMQ has enforced a hard 30-minute `consumer_timeout` on manual-ack deliveries since 3.8.15; the
broker is `rabbitmq:3-management` (`deploy/docker-compose.yml:86`), i.e. 3.13.x at time of writing, so
the limit applies. Exceeding it closes the **channel** and requeues the message.

**No single pass through `Consume` is designed to approach 30 minutes**, but the budget is not as
generous as it looks, because the in-process retry delay is held *inside* the unacked delivery (§3.4).
Worst case with `Exponential(4, 5s, 2min, 15s)`: four waits capped at 2 minutes each ≈ **8 minutes of
pure delay**, plus five executions of the handler. Each execution can include an external Stripe API
call (`:115`, `:289`, `:294-295`), several database round-trips, PDF generation and an SMTP send
(`:448-450`) — none of which has an explicit timeout set in the messaging path. Five sequential
attempts each blocking ~4 minutes on a hung SMTP server would cross the limit.

If it is crossed, the failure mode is nasty and self-reinforcing: the channel closes, the message is
requeued by the broker, the retry counter (held in memory) resets to zero, and the whole sequence
runs again — including every non-guarded side effect such as the invoice e-mail (§3.5).

The long-running work in this system is **transcoding**, and it is explicitly *not* on this path: it
runs as a Hangfire job in-process (`MyHub.VideoHosting.API/Program.cs:331`), with its own
ffmpeg/ffprobe ceilings configured in minutes and hours (`Program.cs:339-348`) and a two-hour
`stop_grace_period` on the container (`deploy/docker-compose.yml:100`). **This is the finding that
matters most for the planned transcode-worker extraction:** an ffmpeg ladder that today runs for two
hours under Hangfire cannot simply be moved behind a manual-ack RabbitMQ consumer. At 30 minutes the
broker will close the channel and requeue — and the second worker will start the same transcode
again, alongside the first, which is still running.

## 4. Gap table

Verdicts: **Present** (configured in this repo), **Present [framework]** (framework default, not
chosen here), **Absent**, **N/A**.

| Property | P1 — Mailbox producer | C1 — `StripeMessageReceiver` (RabbitMQ) | C1 — `StripeMessageReceiver` (in-memory, Testing) |
| --- | --- | --- | --- |
| Manual ack | N/A (producer) | **Present [framework]** — ack after consume pipe completes | N/A (no AMQP ack in the in-memory transport) |
| Prefetch set | N/A | **Absent** — never set in source (`PrefetchCount` appears nowhere); framework default applies | N/A |
| DLX configured | N/A | **Absent** — no `x-dead-letter-exchange`; MassTransit `_error` transport used instead (`UnprocessableBillingEventException.cs:9`) | **Absent** — in-memory `_error` endpoint only, non-durable |
| Attempt cap | N/A | **Present** — `Exponential(4, …)`, `MessagingServiceExtensions.cs:64` | **Present** — same policy, `MessagingServiceExtensions.cs:30` |
| Idempotency key | **Absent** — `StripeEventDTO` carries no id (`StripeEventDTO.cs:11-12`) | **Absent** — no Stripe event id extracted or persisted; per-branch state guards only (`:210-218`, `:279-286`, `:150-153`) | **Absent** — same code path |
| Correct nack on exception | N/A | **Present** — both catches rethrow (`:386`, `:396`); never nack-with-requeue, never ack-on-failure | **Present** — same code path |
| Publisher confirms | **Present [framework]** — host default; not set in source (`MailboxService/Program.cs:52-59`) | N/A | N/A |
| Outbox / transactional publish | **N/A** — mailbox has no database | **Absent** — no `UseInMemoryOutbox`/`AddEntityFrameworkOutbox`; DB writes and the Hangfire schedule (`:331`, `:336`) are not atomic | **Absent** |
| Durable queue/exchange | **Present [framework]** | **Present [framework]** | **N/A** — in-memory, lost on restart |
| Automatic connection recovery | **Present [framework]** | **Present [framework]** | N/A |
| `_error` queue monitored | N/A | **Absent** — no `Fault<T>` consumer, no consumer on `_error`, no alerting | **Absent** |
| Explicit endpoint/queue naming | **Absent** — no `EndpointNameFormatter`, no `ReceiveEndpoint` | **Absent** — same | **Absent** — same |
| AMQP-level test coverage | **Absent** | **Absent** — all tests use in-memory or the harness (`AppFixture.cs:20`, `StripeWebhookFailLoudTests.cs:86`) | N/A |

## 5. Risks

Ranked by severity, payment path weighted highest. Everything on this list *is* the payment path —
it is currently the only thing on RabbitMQ.

### R1 — No event-id deduplication; a redelivery re-sends an invoice (High)

A redelivered `invoice.payment_succeeded` re-enters `ProcessInvoice` (`StripeMessageReceiver.cs:144`)
even when the subscription-dates write is a confirmed no-op, because the invoice call precedes the
0-row check at `:152-153`. The customer receives a duplicate invoice PDF by e-mail. Redelivery is not
hypothetical: a process restart mid-retry, an ack timeout (§3.8), or a manual requeue from `_error`
all produce one. With no Stripe event id persisted anywhere (§3.5) there is no cheap way to detect it
after the fact, either.

### R2 — `_error` queue is a silent black hole (High)

Every permanently rejected billing event — a renewal with no resolvable period (`:128`), a paid
checkout for an unknown user (`:200`), a payment matching no recurring price (`:306`) — lands in
`StripeMessageReceiver_error`, where **nothing consumes it, nothing counts it, and nothing alerts**.
Each of these is by construction a paid-but-no-access customer. The code goes to real trouble to fail
loud (`:382-386`), and then the loudness terminates in a queue nobody watches. The fail-loud design is
only as good as the thing listening at the other end.

### R3 — A misconfigured account id or `PaymentMode` discards live events permanently (High)

`EventBelongsToThisDeploy` returning false (`:76`, `:374-377`) and `!provider.IsEnabled` (`:65-69`)
both **ack and return**. That is correct for fan-out, but in this single-tenant-per-VPS topology
(`deploy/RUNBOOK.md:3`) there is exactly one consumer, so a wrong connect-account id or an unset
`PaymentMode` (`deploy/docker-compose.yml:129`, defaulting to `None`) means every payment event is
acked and dropped, forever, with only an Information-level log line. Stripe has already been told the
webhook succeeded (§2, finding 4), so nothing upstream will ever resend.

### R4 — Missing broker env var silently falls back to `localhost`/`guest` (Medium)

Both hosts read `config["RabbitMQ:Host"] ?? "localhost"` with `guest`/`guest` credentials
(`MessagingServiceExtensions.cs:39-42`, `MailboxService/Program.cs:55-58`). Neither
`appsettings.json` nor `appsettings.Production.json` defines a `RabbitMQ` section, so in production
these fallbacks are one missing `.env` line away from being live. The result is not a crash: the
service starts, MassTransit retries a connection to a broker that will never answer, health looks
fine, and Stripe events are accepted by the mailbox and then dropped when the publish fails. This is
the same class of foot-gun the codebase already guards against for `ADMIN_PASSWORD`, which refuses to
start when unset (`deploy/docker-compose.yml:114-118`).

### R5 — 30-minute ack timeout will break the planned transcode worker (Medium now, High on extraction)

Detailed in §3.8. Today's handlers are unlikely but not guaranteed to stay under the limit (five
attempts × unbounded SMTP/Stripe/PDF work + up to ~8 minutes of retry delay held unacked). The moment
the transcode worker is extracted onto this transport with the same defaults, jobs already budgeted at
two hours (`deploy/docker-compose.yml:100`) will exceed it deterministically, and the requeue will
start a **second concurrent transcode of the same asset** while the first is still running.

### R6 — Unauthenticated webhook endpoint can force retry work (Medium)

The mailbox publishes anything posted to `/` (`MailboxController.cs:22-32`), including a request with
no `Stripe-Signature` header (§2, finding 6). It is internet-facing through Traefik
(`deploy/docker-compose.yml:204-208`) with no rate limit or auth. Each junk message costs the API five
consume attempts spread over up to ~8 minutes of held prefetch slots before faulting to `_error`,
which also buries genuine failures in noise.

### R7 — Cooling-off guard can re-fire across the UTC day boundary (Medium)

Detailed in §3.5. A redelivery landing on a different UTC day recomputes different subscription dates,
fails the exact-equality guard (`:282-283`), and schedules a second deferred Hangfire subscription
(`:336`) plus a duplicate invoice (`:342`).

### R8 — DB write and Hangfire schedule are not atomic (Medium)

On the cooling-off path the dates are written (`:331`) and the Hangfire job scheduled (`:336`) as two
separate operations. The ordering comment at `:328-330` shows this was already reasoned about and
improved — dates first, so a failure leaves no orphan job. The residual window is the reverse: dates
written, then the schedule or the `AssignHangfireJobIdToUser` call (`:337`) fails. The user then has
subscription dates but no job id, which the idempotency guard at `:280-281` reads as "not yet
applied" — so a redelivery correctly re-runs it. This one mostly self-heals; it is listed for
completeness.

### R9 — No AMQP-level test coverage and no explicit topology (Low, but compounding)

Every queue name, every argument, the prefetch count and the ack semantics are MassTransit defaults
that no test pins and no file records (§1.2, §4). A MassTransit major-version upgrade can change any
of them, and nothing in CI would notice. This is what makes the rest of this document necessary
reading rather than a formality.

### R10 — Classic queues on a single-node broker with no TTL or length bound (Low)

No `x-queue-type` (classic, not quorum), no `x-message-ttl`, no `x-max-length`
(§1.2). The `_error` and `_skipped` queues grow without bound — acceptable at current volume, and
combined with R2 arguably desirable (nothing is auto-discarded), but it is an unbounded resource on a
broker whose durability is one Docker volume (`deploy/docker-compose.yml:92`).

## 6. Recommendations

**Proposed only — none of these is implemented by this ticket.** Ordered by value-to-effort.

1. **Consume the `_error` queue (fixes R2).** The cheapest large win. A `IConsumer<Fault<StripeEventDTO>>`,
   or a dedicated receive endpoint on `StripeMessageReceiver_error`, that logs at Critical and e-mails
   the operator turns a silent black hole into an alert, using the SMTP path the system already has.
   Does not change any billing logic.
2. **Persist the Stripe event id as a deduplication key (fixes R1, R7).** Extract the event id during
   `VerifyAndParseWebhook`, carry it on a new field of `StripeEventDTO`, and insert it into a table
   with a unique constraint at the top of `Consume`; a duplicate-key violation means "already
   processed" → log and ack. This replaces six hand-rolled per-branch guards with one gate and closes
   the invoice-duplication window that none of those guards covers. Requires an EF migration.
3. **Fail fast on missing broker configuration (fixes R4).** Drop the `?? "localhost"` / `?? "guest"`
   fallbacks in the non-Development path and throw at startup when `RabbitMQ:Host` is unset under
   `Production`, matching the existing `ADMIN_PASSWORD` precedent.
4. **Make the topology explicit (fixes R9, and is a prerequisite for R5).** Replace the bare
   `ConfigureEndpoints(context)` with an explicit `ReceiveEndpoint` that names the queue, sets
   `PrefetchCount` and `ConcurrentMessageLimit` deliberately, and pins `x-queue-type` if quorum queues
   are ever wanted. Names become versioned facts rather than framework trivia. **Note:** changing the
   endpoint name changes the queue name, which strands anything sitting in the old queue — do it in a
   window where both queues are drained, and drain `_error` first.
5. **Before extracting the transcode worker, decide the long-job strategy (fixes R5).** Options, in
   rough order of preference: (a) keep the ack short — the message triggers the job and acks
   immediately, with progress tracked in the database rather than by holding a delivery open; (b) raise
   `consumer_timeout` on the broker, which is a broker-wide config change, not an application one; (c)
   use a heartbeat/lease pattern with a bounded chunk size. Option (a) is the only one that also gives
   idempotent restart semantics, and it is what the current Hangfire design already effectively does.
6. **Guard the invoice send specifically (partial R1 mitigation, independent of #2).** Even without an
   event-id table, moving the `ProcessInvoice` call after the 0-row check on the renewal path
   (`:140-152`), and skipping it when the update affected no rows, removes the most visible duplicate
   side effect. Cheap, local, no migration — worth doing even if #2 lands later.
7. **Record invoice-send failures somewhere other than the log (mitigates the §3.6 swallow).** A flag
   or a small retry table means a failed invoice is recoverable instead of being a log line nobody
   reads. Keep the swallow — the reasoning at `:346-348` is right — but stop making it terminal.
8. **Authenticate or rate-limit the mailbox endpoint (fixes R6).** Rejecting a request with no
   `Stripe-Signature` header at `MailboxController.cs:26` before publishing costs one `if` and removes
   the cheapest abuse vector. Full signature verification at the edge is the stronger option but
   duplicates work the consumer already does and would need the signing key in a second container.
9. **Add one integration test over a real broker (fixes R9).** A Testcontainers-backed RabbitMQ in the
   suite would pin ack semantics, retry counts and the `_error` routing that nothing currently
   verifies. Note this repository's tests deliberately avoid live infra (`AppFixture.cs:20`) and
   Docker is not available on the current development machine, so this is a CI-only proposal.

## 7. Unknowns

Things this audit could **not** settle from source alone. Each needs the running broker
(`docker compose exec rabbitmq rabbitmqctl …`, or the management UI on the `rabbitmq:3-management`
image) or a package-internals check.

- **U1 — Exact queue and exchange names.** Derived from MassTransit's default endpoint-name formatter
  because no formatter is configured; stated as `StripeMessageReceiver`,
  `StripeMessageReceiver_error`, `StripeMessageReceiver_skipped` and the message-type exchange
  `MyHub.StripeEvents.DTOs:StripeEventDTO`. Confirm with `rabbitmqctl list_queues` /
  `list_exchanges`.
- **U2 — Whether publisher confirmation is actually on.** Believed to be the MassTransit RabbitMQ host
  default; not set in source (`MailboxService/Program.cs:52-59`). Confirm against the MassTransit
  8.3.0 source or by observing publish behaviour with the broker stopped.
- **U3 — The effective prefetch count.** Never set in source; the framework's default is
  environment-dependent (it is derived from processor count in MassTransit). Read the real value with
  `rabbitmqctl list_consumers` on a running API container — the answer differs between a 2-vCPU VPS
  and a developer laptop.
- **U4 — Declared queue arguments as they exist on the broker.** Source declares none, but a queue
  created by an earlier version of the code, or by hand, keeps its original arguments — RabbitMQ
  rejects a redeclare with different arguments (`PRECONDITION_FAILED`), and MassTransit would fail to
  start rather than change them. `rabbitmqctl list_queues name arguments durable auto_delete` settles
  both the arguments and whether any pre-existing queue is blocking a topology change.
- **U5 — Current depth of `_error` and `_skipped`.** Directly answers "how many paid customers are
  currently stuck?" (R2). `rabbitmqctl list_queues name messages` on each tenant VPS.
- **U6 — The broker's effective `consumer_timeout`.** Assumed to be the 30-minute default for
  `rabbitmq:3-management`; no `rabbitmq.conf` is mounted in either compose file, so the image default
  should apply. Confirm with `rabbitmqctl eval 'application:get_env(rabbit, consumer_timeout).'`.
- **U7 — The exact RabbitMQ patch version.** The tag `rabbitmq:3-management`
  (`deploy/docker-compose.yml:86`) is a moving tag, so different tenant VPSs may be running different
   3.x versions depending on when each last pulled. Only matters for U6's default.
- **U8 — Whether a second repository holds further producers or consumers.** Per KAN-97's instruction,
  this was **not** investigated. The ClientApp is a separate repository, but it is a browser SPA and
  cannot speak AMQP, so it is not a plausible location for one. `deploy/RUNBOOK.md:14` also references
  a `StripeEvents.RedistributionService` — a central multi-tenant redistribution component explicitly
  **out of scope for the single-tenant deploy** and **not present in this repository**. If it exists
  elsewhere, it is a third RabbitMQ participant and is not covered by this audit.
- **U9 — Whether any message is currently unroutable.** If the API has never started against a given
  broker, the mailbox's published messages go to a fanout exchange with no binding and are silently
  dropped (no alternate-exchange is configured). Whether this has happened is only visible in broker
  metrics, not in source.
