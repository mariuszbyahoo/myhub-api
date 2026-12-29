using MyHub.StripeEvents.DTOs;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Email;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// KAN-100: a billing event that faults (here: the permanently-unprocessable renewal) must not die silently
    /// in StripeMessageReceiver_error. The fault consumer has to see it, log Critical and e-mail the operator —
    /// and a broken mailer must not cost the log line or fault the alert consumer itself.
    /// </summary>
    public class StripeEventFaultConsumerTests
    {
        private const string AdminEmail = "operator@example.test";
        private const string Body = "{\"id\":\"evt_faulted\"}";

        private static async Task<(bool observed, bool faultConsumerAcked, CapturingLoggerProvider logs, FakeEmailService email)> PublishUnprocessableRenewal(bool mailerThrows)
        {
            // invoice.payment_succeeded with no subscription and no period -> UnprocessableBillingEventException.
            var evt = new PaymentWebhookEvent
            {
                Type = PaymentEventType.SubscriptionRenewed,
                RawType = "invoice.payment_succeeded",
                AccountId = "acct_test",
                CustomerId = "cus_test",
            };
            var logs = new CapturingLoggerProvider();
            var email = new FakeEmailService(mailerThrows);

            var services = new ServiceCollection();
            services.AddLogging(b => b.AddProvider(logs));
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["AdminEmail"] = AdminEmail, ["WebsiteName"] = "MyHub" })
                .Build());
            services.AddSingleton<IBackgroundJobClient>(new StripeWebhookFailLoudTests.FakeBackgroundJobClient());
            services.AddScoped<IPaymentProvider>(_ => new StripeWebhookFailLoudTests.FakePaymentProvider(evt));
            services.AddScoped<IUsersRepository>(_ => new StripeWebhookFailLoudTests.FakeUsersRepository(null));
            services.AddScoped<ISubscriptionPlanService>(_ => new StripeWebhookFailLoudTests.FakeSubscriptionPlanService());
            services.AddSingleton<IEmailService>(email);
            // Same pair of registrations as MessagingServiceExtensions.
            services.AddMassTransitTestHarness(x =>
            {
                x.AddConsumer<StripeMessageReceiver>();
                x.AddConsumer<StripeEventFaultConsumer>();
            });

            var provider = services.BuildServiceProvider();
            var harness = provider.GetRequiredService<ITestHarness>();
            await harness.Start();
            try
            {
                await harness.Bus.Publish(new StripeEventDTO { StripeSignature = "sig", JsonRequestBody = Body });
                var faultConsumer = harness.GetConsumerHarness<StripeEventFaultConsumer>();
                var observed = await faultConsumer.Consumed.Any<Fault<StripeEventDTO>>(x =>
                    x.Context.Message.Exceptions.Any(e => e.ExceptionType.Contains(nameof(UnprocessableBillingEventException))));
                var acked = await faultConsumer.Consumed.Any<Fault<StripeEventDTO>>(x => x.Exception == null);
                return (observed, acked, logs, email);
            }
            finally
            {
                await harness.Stop();
            }
        }

        [Fact]
        public async Task Faulted_billing_event_is_logged_critical_and_mailed_to_the_operator()
        {
            var (observed, acked, logs, email) = await PublishUnprocessableRenewal(mailerThrows: false);

            Assert.True(observed, "the fault consumer never saw the faulted StripeEventDTO");
            Assert.True(acked);
            var critical = Assert.Single(logs.Entries, e => e.Level == LogLevel.Critical && e.Category == typeof(StripeEventFaultConsumer).FullName);
            Assert.Contains(nameof(UnprocessableBillingEventException), critical.Message);
            // KAN-172: identifiers only — the event id, never the raw body / event JSON.
            Assert.Contains("evt_faulted", critical.Message);
            Assert.DoesNotContain(Body, critical.Message);
            var sent = Assert.Single(email.Sent);
            Assert.Equal(AdminEmail, sent.Recipient);
            Assert.Contains("evt_faulted", sent.Message);
            Assert.DoesNotContain(Body, sent.Message);
        }

        [Fact]
        public async Task A_failing_mailer_does_not_lose_the_critical_log_or_fault_the_consumer()
        {
            var (observed, acked, logs, email) = await PublishUnprocessableRenewal(mailerThrows: true);

            Assert.True(observed);
            Assert.True(acked, "a mail failure faulted the alert consumer (it would be retried and re-send)");
            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Critical && e.Category == typeof(StripeEventFaultConsumer).FullName);
            Assert.True(email.Attempts > 0);
            Assert.Empty(email.Sent);
        }

        // ── fakes ─────────────────────────────────────────────────────────────────────────────────
        internal record LogEntry(string Category, LogLevel Level, string Message);

        internal class CapturingLoggerProvider : ILoggerProvider
        {
            public ConcurrentQueue<LogEntry> Entries { get; } = new();
            public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);
            public void Dispose() { }

            private class CapturingLogger : ILogger
            {
                private readonly string _category;
                private readonly ConcurrentQueue<LogEntry> _entries;
                public CapturingLogger(string category, ConcurrentQueue<LogEntry> entries) { _category = category; _entries = entries; }
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                    => _entries.Enqueue(new LogEntry(_category, logLevel, formatter(state, exception)));
            }
        }

        internal record SentEmail(string Recipient, string Subject, string Message);

        internal class FakeEmailService : IEmailService
        {
            private readonly bool _throws;
            private int _attempts;
            public FakeEmailService(bool throws) => _throws = throws;
            public ConcurrentQueue<SentEmail> Sent { get; } = new();
            public int Attempts => _attempts;

            public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName)
            {
                System.Threading.Interlocked.Increment(ref _attempts);
                if (_throws) throw new InvalidOperationException("SMTP down");
                Sent.Enqueue(new SentEmail(recipientEmail, subject, message));
                return Task.FromResult(true);
            }
            public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink) => throw new NotImplementedException();
            public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink) => throw new NotImplementedException();
            public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink) => throw new NotImplementedException();
            public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null) => throw new NotImplementedException();
        }
    }
}
