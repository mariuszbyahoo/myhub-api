using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Stripe;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // /StripeAccounts at the REAL HTTP boundary. Creating a link may create a Stripe Connect account on the platform,
    // so only the admin-only, CSRF-protected POST does it; GET OnboardingRefresh is a plain redirect. Self-hosts just
    // the controller with a fake onboarding service (same shape as ErrorControllerAuthTests) — Stripe is never called.
    public class StripeAccountsControllerAuthTests
    {
        private const string RefreshRoute = "/StripeAccounts/OnboardingRefresh";
        private const string IsSetUpRoute = "/StripeAccounts/IsSetUp";
        private const string SpaRefreshUrl = "https://spa.test.local/admin/payments/onboarding-refresh";
        private const string OnboardingUrl = "https://connect.stripe.test/onboard";

        public enum As { Anonymous, NonAdmin, Admin }

        private static (TestServer server, HttpClient client, CountingOnboarding onboarding) Host(As identity)
            => Host(identity, new CountingOnboarding(), new FakeConnectAccounts(), PaymentMode.Standalone);

        private static (TestServer server, HttpClient client, CountingOnboarding onboarding) Host(
            As identity, CountingOnboarding onboarding, FakeConnectAccounts connectAccounts, PaymentMode mode)
        {
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(StripeAccountsController).Assembly);
                    services.AddSingleton<IStripeOnboardingService>(onboarding);
                    services.AddSingleton<IConnectAccountsService>(connectAccounts);
                    services.AddSingleton<IPaymentProvider>(new FakeProvider(mode));
                    services.AddSingleton<IStripeOnboardingLinkTargets>(new FixedLinkTargets());
                    services.AddSingleton(new SpaOrigins(new[] { SpaOrigin }));
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization();
                    services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(JwtBearerDefaults.AuthenticationScheme, o => { });
                    TestAuthHandler.Identity = identity;
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            var server = new TestServer(builder);
            var client = server.CreateClient();
            return (server, client, onboarding);
        }

        // ── OnboardingRefresh ────────────────────────────────────────────────────────

        [Theory]
        [InlineData(As.Anonymous)]
        [InlineData(As.NonAdmin)]
        [InlineData(As.Admin)]
        public async Task Onboarding_refresh_redirects_to_the_spa_and_creates_nothing(As identity)
        {
            var onboarding = new CountingOnboarding();
            var connect = new FakeConnectAccounts();
            var (server, client, _) = Host(identity, onboarding, connect, PaymentMode.Connect);
            using (server)
            {
                var res = await client.GetAsync(RefreshRoute);

                Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
                Assert.Equal(SpaRefreshUrl, res.Headers.Location?.ToString());
                Assert.Equal(0, onboarding.AccountsCreated);
                Assert.Equal(0, onboarding.ExistingAccountLinks);
                Assert.Empty(connect.Saved);
            }
        }

        // ── IsSetUp: unchanged, pinned so the gate stays identical on both routes ────

        [Theory]
        [InlineData(As.Anonymous, HttpStatusCode.Unauthorized)]
        [InlineData(As.NonAdmin, HttpStatusCode.Forbidden)]
        [InlineData(As.Admin, HttpStatusCode.OK)]
        public async Task IsSetUp_keeps_its_admin_gate(As identity, HttpStatusCode expected)
        {
            var (server, client, _) = Host(identity);
            using (server)
            {
                var res = await client.GetAsync(IsSetUpRoute);

                Assert.Equal(expected, res.StatusCode);
            }
        }

        // ── POST onboarding-link (KAN-227 / RR-API-18) ───────────────────────────────

        private const string OnboardingLinkRoute = "/StripeAccounts/onboarding-link";

        private const string SpaOrigin = "https://spa.test.local";

        private static Task<HttpResponseMessage> PostOnboardingLink(HttpClient client, string? origin = SpaOrigin, bool csrfHeader = true)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, OnboardingLinkRoute);
            if (origin != null) request.Headers.Add("Origin", origin);
            if (csrfHeader) request.Headers.Add(RequireSpaOriginAttribute.HeaderName, RequireSpaOriginAttribute.HeaderValue);
            return client.SendAsync(request);
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("https://evil.test", true)]
        [InlineData(SpaOrigin, false)]
        public async Task Onboarding_link_without_the_csrf_layers_is_403_and_creates_no_account(string? origin, bool csrfHeader)
        {
            var onboarding = new CountingOnboarding();
            var (server, client, _) = Host(As.Admin, onboarding, new FakeConnectAccounts(), PaymentMode.Connect);
            using (server)
            {
                var res = await PostOnboardingLink(client, origin, csrfHeader);

                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                Assert.Contains("csrf_failed", await res.Content.ReadAsStringAsync());
                Assert.Equal(0, onboarding.AccountsCreated);
            }
        }

        [Theory]
        [InlineData(As.Anonymous, HttpStatusCode.Unauthorized)]
        [InlineData(As.NonAdmin, HttpStatusCode.Forbidden)]
        public async Task Onboarding_link_rejects_non_admins_and_creates_no_account(As identity, HttpStatusCode expected)
        {
            var onboarding = new CountingOnboarding();
            var connect = new FakeConnectAccounts();
            var (server, client, _) = Host(identity, onboarding, connect, PaymentMode.Connect);
            using (server)
            {
                var res = await PostOnboardingLink(client);

                Assert.Equal(expected, res.StatusCode);
                Assert.Equal(0, onboarding.AccountsCreated);
                Assert.Equal(0, onboarding.ExistingAccountLinks);
                Assert.Empty(connect.Saved);
            }
        }

        [Fact]
        public async Task Admin_onboarding_link_returns_200_with_the_url_and_saves_the_new_account()
        {
            var onboarding = new CountingOnboarding();
            var connect = new FakeConnectAccounts();
            var (server, client, _) = Host(As.Admin, onboarding, connect, PaymentMode.Connect);
            using (server)
            {
                var res = await PostOnboardingLink(client);

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(OnboardingUrl, body.RootElement.GetProperty("url").GetString());
                Assert.Equal(1, onboarding.AccountsCreated);
                Assert.Equal(new[] { "acct_new" }, connect.Saved);
            }
        }

        [Fact]
        public async Task Admin_onboarding_link_resumes_the_stored_account_instead_of_creating_another()
        {
            var onboarding = new CountingOnboarding();
            var connect = new FakeConnectAccounts { StoredAccountId = "acct_existing" };
            var (server, client, _) = Host(As.Admin, onboarding, connect, PaymentMode.Connect);
            using (server)
            {
                var res = await PostOnboardingLink(client);

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal(0, onboarding.AccountsCreated);
                Assert.Equal(1, onboarding.ExistingAccountLinks);
                Assert.Equal(new[] { "acct_existing" }, connect.Saved);
            }
        }

        [Theory]
        [InlineData(PaymentMode.Standalone)]
        [InlineData(PaymentMode.None)]
        public async Task Onboarding_link_outside_connect_mode_is_409_not_applicable(PaymentMode mode)
        {
            var onboarding = new CountingOnboarding();
            var (server, client, _) = Host(As.Admin, onboarding, new FakeConnectAccounts(), mode);
            using (server)
            {
                var res = await PostOnboardingLink(client);

                Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
                Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
                using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal("not_applicable", body.RootElement.GetProperty("code").GetString());
                Assert.Equal(0, onboarding.AccountsCreated);
            }
        }

        [Fact]
        public async Task Onboarding_link_stripe_failure_is_problem_details_without_stripe_detail()
        {
            var onboarding = new CountingOnboarding { Fail = true };
            var connect = new FakeConnectAccounts();
            var (server, client, _) = Host(As.Admin, onboarding, connect, PaymentMode.Connect);
            using (server)
            {
                var res = await PostOnboardingLink(client);
                var raw = await res.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
                Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
                using var body = JsonDocument.Parse(raw);
                Assert.Equal("stripe_integration", body.RootElement.GetProperty("code").GetString());
                Assert.DoesNotContain(StripeSecretDetail, raw);
                Assert.Empty(connect.Saved);
            }
        }

        // ---- fakes ----

        private const string StripeSecretDetail = "stripe-internal-error-detail";

        private sealed class FixedLinkTargets : IStripeOnboardingLinkTargets
        {
            public string RefreshUrl => SpaRefreshUrl;
        }

        private sealed class CountingOnboarding : IStripeOnboardingService
        {
            public int AccountsCreated;
            public int ExistingAccountLinks;
            public bool Fail;

            public StripeResultDto<StripeConnectAccountStatus> GetAccountStatus(string id) => throw new NotImplementedException();

            public StripeResultDto<AccountCreationResultDto> GenerateConnectAccountLink()
            {
                if (Fail) return new StripeResultDto<AccountCreationResultDto>(false, null, StripeSecretDetail);
                AccountsCreated++;
                return new StripeResultDto<AccountCreationResultDto>(true, new AccountCreationResultDto(OnboardingUrl, "acct_new"), string.Empty);
            }

            public StripeResultDto<AccountCreationResultDto> GenerateConnectAccountLink(string existingAccountId)
            {
                if (Fail) return new StripeResultDto<AccountCreationResultDto>(false, null, StripeSecretDetail);
                ExistingAccountLinks++;
                return new StripeResultDto<AccountCreationResultDto>(true, new AccountCreationResultDto(OnboardingUrl, existingAccountId), string.Empty);
            }
        }

        private sealed class FakeConnectAccounts : IConnectAccountsService
        {
            public string StoredAccountId = string.Empty;
            public readonly List<string> Saved = new();
            public string GetConnectedAccountId() => StoredAccountId;
            public Task<bool> CanBeQueriedOnStripe(string accountId) => Task.FromResult(false);
            public Task EnsureSaved(string accountId) { Saved.Add(accountId); return Task.CompletedTask; }
        }

        private sealed class FakeProvider : IPaymentProvider
        {
            public FakeProvider(PaymentMode mode) => Mode = mode;
            public PaymentMode Mode { get; }
            public bool IsEnabled => true;
            public Task<string> CreateSubscriptionCheckoutAsync(string priceId, string customerId, bool hasDeclinedCoolingOffPeriod, string? language = null) => throw new NotImplementedException();
            public Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string customerId, bool waiverAccepted = false) => throw new NotImplementedException();
            public Task<bool> HasActiveSubscriptionAsync(string customerId) => throw new NotImplementedException();
            public Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId) => throw new NotImplementedException();
            public Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId) => throw new NotImplementedException();
            public Task<bool> IsCheckoutPaidAsync(string sessionId) => throw new NotImplementedException();
            public string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null) => throw new NotImplementedException();
            public Task<bool> RefundLatestPaymentAsync(string customerId) => throw new NotImplementedException();
            public Task<bool> RefundPaymentAsync(string paymentReference) => throw new NotImplementedException();
            public Task<bool> CancelSubscriptionsAsync(string customerId) => throw new NotImplementedException();
            public Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId) => throw new NotImplementedException();
            public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature) => throw new NotImplementedException();
            public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson) => throw new NotImplementedException();
            public Task<IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, IReadOnlyCollection<string> rawTypes, System.Threading.CancellationToken ct = default) => throw new NotImplementedException();
            public bool EventBelongsToThisDeploy(string? eventAccountId) => throw new NotImplementedException();
        }

        private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public static As Identity;

            public TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (Identity == As.Anonymous) return Task.FromResult(AuthenticateResult.NoResult());

                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "user-id") };
                if (Identity == As.Admin) claims.Add(new Claim(ClaimTypes.Role, "admin"));

                var identity = new ClaimsIdentity(claims, "Test");
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), JwtBearerDefaults.AuthenticationScheme);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }
    }
}
