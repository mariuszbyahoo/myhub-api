using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// A stand-in ICheckoutService for hosts that self-host SettingsController: only the payments switch is
    /// answered, everything else throws — the public config must never reach for a checkout operation.
    /// </summary>
    internal sealed class StubCheckoutService : ICheckoutService
    {
        public StubCheckoutService(bool paymentsEnabled) => PaymentsEnabled = paymentsEnabled;

        /// <summary>What the production chain answers for a mode: the active provider's IsEnabled, which is
        /// false for None only (PaymentProviderTests pins that per provider).</summary>
        public static StubCheckoutService For(PaymentMode mode) => new(mode != PaymentMode.None);

        public bool PaymentsEnabled { get; }
        public Task<bool> HasUserActiveSubscription(string customerId) => throw new NotSupportedException();
        public Task<bool> ReconcileSubscriptionDatesFromStripe(string customerId) => throw new NotSupportedException();
        public Task<string> CreateNewSession(string priceId, string stripeCustomerId, bool HasDeclinedCoolingOffPeriod = false, string? language = null) => throw new NotSupportedException();
        public Task<string> CreateOneTimeContentCheckout(string priceId, string stripeCustomerId, bool waiverAccepted = false) => throw new NotSupportedException();
        public Task<bool> IsSessionPaymentPaid(string sessionId) => throw new NotSupportedException();
        public string CreateDeferredSubscription(string customerId, string priceId, TimeSpan TrialPeriod) => throw new NotSupportedException();
        public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc) => throw new NotSupportedException();
        public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc, string? language) => throw new NotSupportedException();
        public Task<bool> RefundCanceledOrder(string userId) => throw new NotSupportedException();
        public Task<bool> RefundPayment(string paymentReference) => throw new NotSupportedException();
        public Task<bool> CancelSubscription(string userId) => throw new NotSupportedException();
    }

    // KAN-132: GET /Settings/public carries the per-deploy payments switch, so the SPA can drop subscribe
    // CTAs that would only ever reach a 503 on a PaymentMode=None instance. A boolean on purpose — the
    // mode NAME (which billing arrangement the instance runs on) must not reach anonymous visitors.
    public class PublicConfigPaymentsTests
    {
        private const string PublicRoute = "/Settings/public";

        [Theory]
        [InlineData(PaymentMode.None, false)]
        [InlineData(PaymentMode.Standalone, true)]
        [InlineData(PaymentMode.Connect, true)]
        public async Task An_anonymous_caller_sees_whether_payments_are_enabled(PaymentMode mode, bool expected)
        {
            var (server, client) = Host(mode);
            using (server)
            {
                var json = JsonDocument.Parse(await Anonymous(client)).RootElement;

                var enabled = json.GetProperty("paymentsEnabled");
                Assert.True(enabled.ValueKind is JsonValueKind.True or JsonValueKind.False);
                Assert.Equal(expected, enabled.GetBoolean());
            }
        }

        [Theory]
        [InlineData(PaymentMode.None)]
        [InlineData(PaymentMode.Standalone)]
        [InlineData(PaymentMode.Connect)]
        public async Task The_payment_mode_name_is_exposed_nowhere_in_the_payload(PaymentMode mode)
        {
            // The whole point of choosing a bool: no property called anything like "paymentMode", and no
            // string value anywhere in the document that names a mode.
            var (server, client) = Host(mode);
            using (server)
            {
                var root = JsonDocument.Parse(await Anonymous(client)).RootElement;

                var paymentProperties = new List<string>();
                var strings = new List<string>();
                Walk(root, paymentProperties, strings);

                Assert.Equal(new[] { "paymentsEnabled" }, paymentProperties);
                foreach (var name in new[] { nameof(PaymentMode.Standalone), nameof(PaymentMode.Connect) })
                    Assert.DoesNotContain(strings, s => s.Contains(name, StringComparison.OrdinalIgnoreCase));
            }
        }

        [Fact]
        public async Task The_public_payload_carries_exactly_the_hand_picked_fields()
        {
            // No other setting leaks: a new top-level field on this anonymous route is a deliberate,
            // reviewed decision, so it has to be added to this list by hand.
            var (server, client) = Host(PaymentMode.Standalone);
            using (server)
            {
                var root = JsonDocument.Parse(await Anonymous(client)).RootElement;

                var actual = root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal);
                var expected = new[]
                {
                    "branding", "coolingOffDays", "coolingOffMode", "entryNotice",
                    "paymentsEnabled", "waiverVersion", "webAnalytics", "withdrawalAllowed"
                }.OrderBy(n => n, StringComparer.Ordinal);
                Assert.Equal(expected, actual);
            }
        }

        [Fact]
        public async Task Enums_elsewhere_in_the_payload_still_cross_the_wire_as_names()
        {
            // KAN-43 guard: adding the switch must not disturb the name contract of its neighbours.
            var (server, client) = Host(PaymentMode.Standalone, s => s.CoolingOffMode = CoolingOffMode.DelayedAccess);
            using (server)
            {
                var root = JsonDocument.Parse(await Anonymous(client)).RootElement;

                Assert.Equal("DelayedAccess", root.GetProperty("coolingOffMode").GetString());
                var analyticsMode = root.GetProperty("webAnalytics").GetProperty("mode");
                Assert.Equal(JsonValueKind.String, analyticsMode.ValueKind);
                Assert.Equal("None", analyticsMode.GetString());
            }
        }

        private static void Walk(JsonElement e, List<string> paymentProperties, List<string> strings)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                    {
                        if (p.Name.Contains("payment", StringComparison.OrdinalIgnoreCase)) paymentProperties.Add(p.Name);
                        Walk(p.Value, paymentProperties, strings);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in e.EnumerateArray()) Walk(item, paymentProperties, strings);
                    break;
                case JsonValueKind.String:
                    strings.Add(e.GetString()!);
                    break;
            }
        }

        // ── host plumbing (same shape as EntryNoticeSettingsTests) ───────────────────

        private static (TestServer server, HttpClient client) Host(PaymentMode mode, Action<MyHubSettingsModel>? arrange = null)
        {
            var settings = new StubSettings();
            arrange?.Invoke(settings.Model);
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(SettingsController).Assembly);
                    services.AddSingleton<ISettingsService>(settings);
                    services.AddSingleton(new R2Options());
                    services.AddSingleton<ICheckoutService>(StubCheckoutService.For(mode));
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o => o.AddPolicy("Admin", p => p.RequireRole("admin")));
                    services.AddAuthentication("Bearer")
                        .AddScheme<AuthenticationSchemeOptions, NoSessionAuthHandler>("Bearer", o => { });
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            var server = new TestServer(builder);
            return (server, server.CreateClient());
        }

        /// <summary>A request with NO Authorization header — a visitor who has no session yet.</summary>
        private static async Task<string> Anonymous(HttpClient client)
        {
            var res = await client.GetAsync(PublicRoute);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadAsStringAsync();
        }

        private sealed class StubSettings : ISettingsService
        {
            public MyHubSettingsModel Model = new();
            public MyHubSettingsModel Get() => Model;
            public Task Update(MyHubSettingsModel model) { Model = model; return Task.CompletedTask; }
        }

        /// <summary>Never authenticates anyone — every request here is anonymous.</summary>
        private sealed class NoSessionAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public NoSessionAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
                Task.FromResult(AuthenticateResult.NoResult());
        }
    }
}
