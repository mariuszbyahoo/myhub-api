using MyHub.StripeEvents.DTOs;
using MyHub.VideoHosting.API.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;

namespace MyHub.VideoHosting.API.Composition
{
    /// <summary>
    /// The messaging composition seam. Production dials RabbitMQ at startup; a "Testing" environment gets
    /// an in-process in-memory transport instead, so <c>WebApplicationFactory</c> can boot the real app
    /// without any broker. Same consumer registration either way — only the transport is swapped, so tests
    /// exercise the real wiring. One rule, one place: the choice of transport lives here, not scattered.
    /// </summary>
    public static class MessagingServiceExtensions
    {
        public static IServiceCollection AddMyHubMessaging(this IServiceCollection services, IConfiguration configuration, bool isTesting, bool isProduction)
        {
            // Fail fast: resolved here, at composition time, so a Production instance with a missing/blank
            // RabbitMQ key refuses to start instead of failing later when the bus dials out. Testing never
            // reads broker config — the in-memory transport below needs none.
            var rabbitMq = isTesting ? null : RabbitMqConnectionSettings.Read(key => configuration[key], isProduction);

            return services.AddMassTransit(x =>
            {
                x.AddConsumer<StripeMessageReceiver>();
                // Alerts on Fault<VerifiedStripeEvent> / Fault<StripeEventDTO> — published when a billing
                // event finally lands in StripeMessageReceiver_error, which nothing else consumes.
                x.AddConsumer<StripeEventFaultConsumer>();

                // AddMassTransit registers a bus health check reporting the transport's live state. It is
                // what /health relies on for RabbitMQ: a broker that is down or never came up leaves the
                // API running but consuming nothing, and this check is the one that turns that into a 503.
                x.ConfigureHealthCheckOptions(options =>
                {
                    options.Name = HealthEndpoints.RabbitMq;
                    options.MinimalFailureStatus = HealthStatus.Unhealthy;
                });

                if (isTesting)
                {
                    // No external broker: in-memory transport keeps the bus + consumer wiring real while
                    // dialing nothing out. Tests that need to assert on published events can use the bus
                    // test harness; most never publish, so this is inert.
                    x.UsingInMemory((context, cfg) =>
                    {
                        ConfigureRetry(cfg);
                        cfg.ConfigureEndpoints(context);
                    });
                }
                else
                {
                    x.UsingRabbitMq((context, cfg) =>
                    {
                        cfg.Host(rabbitMq!.Host, "/", h =>
                        {
                            h.Username(rabbitMq.Username);
                            h.Password(rabbitMq.Password);
                        });
                        ConfigureRetry(cfg);
                        cfg.ConfigureEndpoints(context);
                    });
                }
            });
        }

        /// <summary>
        /// Redelivery policy for every receive endpoint. The payment consumer now lets unexpected
        /// failures (DB outage, timeout, Stripe API blip) escape instead of swallowing them, so the
        /// broker — not Stripe, which was already acked by the mailbox endpoint — owns the retry.
        /// Without a policy a single transient blip would fault the message to _error on the first try.
        /// <see cref="UnprocessableBillingEventException"/> is excluded on purpose: it means the event
        /// is permanently unprocessable, so retrying only delays the dead-letter it needs to reach.
        /// </summary>
        private static void ConfigureRetry(IBusFactoryConfigurator cfg)
        {
            cfg.UseMessageRetry(r => ConfigureRetryPolicy(r, RetryIntervals));
        }

        /// <summary>
        /// KAN-172: 5 s, 15 s, 30 s, 1 min, 2 min, 4 min — 7 min 50 s in total, deliberately LONGER than
        /// <c>StripeMessageReceiver.StaleClaimAfter</c> (5 min). The previous ~4 min window ended before an
        /// abandoned claim went stale, so a delivery racing a crashed one could only ever fault. In-memory
        /// retry (no delayed redelivery: that needs the RabbitMQ delayed-exchange plugin or a scheduler
        /// package). It holds the message unacked for the whole window, which stays well under RabbitMQ's
        /// consumer_timeout — ASSUMED to be the 30 min default, not verified on the box. Anything that still
        /// faults is picked up again by the Stripe reconciliation job.
        /// </summary>
        public static readonly TimeSpan[] RetryIntervals =
        {
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4)
        };

        /// <summary>
        /// The retry policy minus its timing, so tests can run it with millisecond intervals. Excluded:
        /// <see cref="UnprocessableBillingEventException"/> (a retry reaches the same verdict) and
        /// <see cref="StripeEventRejectedException"/> (signature / parse / unsupported type — never an event;
        /// the consumer acks it, this is defence in depth).
        /// </summary>
        public static void ConfigureRetryPolicy(IRetryConfigurator r, TimeSpan[] intervals)
        {
            r.Ignore<UnprocessableBillingEventException>();
            r.Ignore<StripeEventRejectedException>();
            r.Intervals(intervals);
        }
    }
}
