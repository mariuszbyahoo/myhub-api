using System.Net;
using System.Net.Http;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // KAN-149: a failed onboarding-link generation used to put ex.Message, ex.InnerException, ex.StackTrace
    // and ex.Source into the result DTO's ErrorMessage, which reaches the caller. Both catch paths must now
    // return a fixed message. Driven through the FakeStripeHttp seam (account_links answers with a Stripe
    // error), so it shares the "stripe-sdk-seam" collection to keep the StripeConfiguration statics serial.
    //
    // KAN-205: the happy paths (new account + link, existing account + link), the GetAccountStatus mapping
    // (Connected / Restricted / Disconnected) and the remaining Stripe error paths — still through the same
    // HTTP seam, so the real SDK (de)serialization and the real request shapes are what is asserted.
    [Collection("stripe-sdk-seam")]
    public class StripeOnboardingServiceTests
    {
        private const string StripeDetail = "No such account: 'acct_secret_internal'";
        private const string StripeErrorJson =
            "{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"" + StripeDetail + "\"}}";
        private const string OnboardingUrl = "https://connect.stripe.test/setup/s/acct_new/abc";

        private static StripeOnboardingService Service() =>
            new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ApiUrl"] = "https://api.test.local",
                    ["ClientUrl"] = "https://spa.test.local",
                }).Build(),
                NullLogger<StripeOnboardingService>.Instance, new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey));

        private static (HttpStatusCode, string) Respond(HttpMethod method, string path, string body) => path switch
        {
            "/v1/accounts" => (HttpStatusCode.OK, "{\"id\":\"acct_new\",\"object\":\"account\"}"),
            _ => (HttpStatusCode.BadRequest, StripeErrorJson),   // /v1/account_links fails
        };

        // Every Stripe call succeeds: a new account is created, then an onboarding link for it.
        private static (HttpStatusCode, string) RespondOk(HttpMethod method, string path, string body) => path switch
        {
            "/v1/accounts" => (HttpStatusCode.OK, "{\"id\":\"acct_new\",\"object\":\"account\"}"),
            "/v1/account_links" => (HttpStatusCode.OK,
                "{\"object\":\"account_link\",\"url\":\"" + OnboardingUrl + "\",\"created\":1700000000,\"expires_at\":1700000300}"),
            _ => (HttpStatusCode.NotFound, StripeErrorJson),
        };

        private static void AssertNoExceptionDetail(string? message)
        {
            Assert.Equal(StripeOnboardingService.OnboardingLinkErrorMessage, message);
            Assert.DoesNotContain("acct_secret_internal", message);
            Assert.DoesNotContain("StackTrace", message);
        }

        // ── KAN-149: link-generation failures ────────────────────────────────────────

        [Fact]
        public void New_account_link_failure_returns_a_generic_message()
        {
            using var http = new FakeStripeHttp(Respond);

            var result = Service().GenerateConnectAccountLink();

            Assert.False(result.Success);
            Assert.Null(result.Data);
            AssertNoExceptionDetail(result.ErrorMessage);
            Assert.Equal("/v1/account_links", http.Last.Path);   // failed at link creation, i.e. inside the catch
        }

        [Fact]
        public void Existing_account_link_failure_returns_a_generic_message()
        {
            using var http = new FakeStripeHttp(Respond);

            var result = Service().GenerateConnectAccountLink("acct_existing");

            Assert.False(result.Success);
            Assert.Null(result.Data);
            AssertNoExceptionDetail(result.ErrorMessage);
            Assert.Equal("/v1/account_links", http.Last.Path);
        }

        // ── Happy paths ──────────────────────────────────────────────────────────────

        [Fact]
        public void New_account_happy_path_creates_a_standard_account_then_an_onboarding_link_for_it()
        {
            using var http = new FakeStripeHttp(RespondOk);

            var result = Service().GenerateConnectAccountLink();

            Assert.True(result.Success);
            Assert.Equal(string.Empty, result.ErrorMessage);
            Assert.NotNull(result.Data);
            Assert.Equal(OnboardingUrl, result.Data!.AccountOnboardingUrl);
            Assert.Equal("acct_new", result.Data.AccountId);

            Assert.Equal(2, http.Requests.Count);
            var create = http.Requests[0];
            Assert.Equal(HttpMethod.Post, create.Method);
            Assert.Equal("/v1/accounts", create.Path);
            Assert.Contains("type=standard", create.Body);

            // The link is for the account Stripe just returned, with the configured refresh/return URLs.
            var link = http.Requests[1];
            Assert.Equal(HttpMethod.Post, link.Method);
            Assert.Equal("/v1/account_links", link.Path);
            var form = WebUtility.UrlDecode(link.Body);
            Assert.Contains("account=acct_new", form);
            Assert.Contains("type=account_onboarding", form);
            Assert.Contains("refresh_url=https://spa.test.local/stripeOnboardingReturn", form);
            Assert.Contains("return_url=https://spa.test.local/stripeOnboardingReturn", form);
        }

        // ── KAN-225: refresh_url must be routable ─────────────────────────────────────

        [Theory]
        [InlineData("https://spa.test.local")]
        [InlineData("https://spa.test.local/")]
        [InlineData("https://spa.test.local, https://www.spa.test.local")]
        [InlineData(" https://spa.test.local/ ;https://other.test.local")]
        public void Refresh_url_points_at_the_spa_onboarding_return_page_on_the_first_client_origin(string clientUrl)
        {
            // Was {ApiUrl}/api/Stripe/OnboardingRefresh — no route matches it, so an expired onboarding link 404'd.
            using var http = new FakeStripeHttp(RespondOk);
            var service = new StripeOnboardingService(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ApiUrl"] = "https://api.test.local",
                    ["ClientUrl"] = clientUrl,
                }).Build(),
                NullLogger<StripeOnboardingService>.Instance, new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey));

            var result = service.GenerateConnectAccountLink("acct_existing");

            Assert.True(result.Success);
            var fields = WebUtility.UrlDecode(Assert.Single(http.Requests).Body)
                .Split('&')
                .Select(p => p.Split('=', 2))
                .ToDictionary(p => p[0], p => p[1]);
            Assert.Equal("https://spa.test.local/stripeOnboardingReturn", fields["refresh_url"]);
            Assert.Equal("https://spa.test.local/stripeOnboardingReturn", fields["return_url"]);
            Assert.DoesNotContain("/api/Stripe/", fields["refresh_url"]);
            Assert.DoesNotContain("api.test.local", fields["refresh_url"]);
        }

        // ── RR-API-20 (KAN-230): refresh_url comes from the API's link targets when registered ──

        [Fact]
        public void Refresh_url_comes_from_the_registered_link_targets_and_return_url_is_unchanged()
        {
            using var http = new FakeStripeHttp(RespondOk);
            var service = new StripeOnboardingService(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ApiUrl"] = "https://api.test.local",
                    ["ClientUrl"] = "https://spa.test.local",
                }).Build(),
                NullLogger<StripeOnboardingService>.Instance, new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey),
                new FixedLinkTargets("https://spa.test.local/admin/payments/onboarding-refresh"));

            var result = service.GenerateConnectAccountLink("acct_existing");

            Assert.True(result.Success);
            var fields = WebUtility.UrlDecode(Assert.Single(http.Requests).Body)
                .Split('&')
                .Select(p => p.Split('=', 2))
                .ToDictionary(p => p[0], p => p[1]);
            Assert.Equal("https://spa.test.local/admin/payments/onboarding-refresh", fields["refresh_url"]);
            Assert.Equal("https://spa.test.local/stripeOnboardingReturn", fields["return_url"]);
        }

        private sealed class FixedLinkTargets : MyHub.VideoHosting.Contracts.Infrastructure.Stripe.IStripeOnboardingLinkTargets
        {
            public FixedLinkTargets(string refreshUrl) => RefreshUrl = refreshUrl;
            public string RefreshUrl { get; }
        }

        [Fact]
        public void Existing_account_happy_path_only_creates_a_link_and_creates_no_new_account()
        {
            using var http = new FakeStripeHttp(RespondOk);

            var result = Service().GenerateConnectAccountLink("acct_existing");

            Assert.True(result.Success);
            Assert.Equal(OnboardingUrl, result.Data!.AccountOnboardingUrl);
            Assert.Equal("acct_existing", result.Data.AccountId);
            var only = Assert.Single(http.Requests);
            Assert.Equal("/v1/account_links", only.Path);
            Assert.Contains("account=acct_existing", WebUtility.UrlDecode(only.Body));
        }

        // ── GetAccountStatus mapping ─────────────────────────────────────────────────

        private static string AccountJson(string cardPayments, string transfers, bool detailsSubmitted, string pastDueJson) =>
            "{\"id\":\"acct_x\",\"object\":\"account\",\"details_submitted\":" + (detailsSubmitted ? "true" : "false") +
            ",\"capabilities\":{\"card_payments\":\"" + cardPayments + "\",\"transfers\":\"" + transfers + "\"}" +
            ",\"requirements\":{\"past_due\":" + pastDueJson + "}}";

        [Theory]
        [InlineData("active", "active", true, "[]", StripeConnectAccountStatus.Connected)]
        [InlineData("active", "active", true, "[\"external_account\"]", StripeConnectAccountStatus.Restricted)]
        [InlineData("inactive", "inactive", false, "[]", StripeConnectAccountStatus.Restricted)]   // onboarding not finished
        [InlineData("inactive", "active", true, "[]", StripeConnectAccountStatus.Disconnected)]   // submitted but not enabled
        public void GetAccountStatus_maps_the_stripe_account_to_a_connect_status(
            string cardPayments, string transfers, bool detailsSubmitted, string pastDue, StripeConnectAccountStatus expected)
        {
            using var http = new FakeStripeHttp((m, path, b) => path == "/v1/accounts/acct_x"
                ? (HttpStatusCode.OK, AccountJson(cardPayments, transfers, detailsSubmitted, pastDue))
                : (HttpStatusCode.NotFound, StripeErrorJson));

            var result = Service().GetAccountStatus("acct_x");

            Assert.True(result.Success);
            Assert.Equal(expected, result.Data);
            Assert.Equal(string.Empty, result.ErrorMessage);
            Assert.Equal(HttpMethod.Get, http.Last.Method);
            Assert.Equal("/v1/accounts/acct_x", http.Last.Path);
        }

        // ── Stripe error paths: no raw Stripe message in the DTO (KAN-209, the KAN-149 follow-ups) ──

        [Fact]
        public void New_account_creation_failure_returns_a_generic_message()
        {
            // KAN-209: CreateStripeAccount (catch StripeException) used to return ex.Message, which
            // GenerateConnectAccountLink() passed straight into the DTO.
            using var http = new FakeStripeHttp((m, path, b) => (HttpStatusCode.BadRequest, StripeErrorJson));

            var result = Service().GenerateConnectAccountLink();

            Assert.False(result.Success);
            Assert.Null(result.Data);
            AssertNoExceptionDetail(result.ErrorMessage);
            Assert.Equal("/v1/accounts", Assert.Single(http.Requests).Path);   // failed at account creation, no link attempted
        }

        [Fact]
        public void Account_lookup_failure_returns_no_stripe_exception_detail()
        {
            // KAN-209: GetStripeAccount (catch StripeException) used to return ex.Message, and GetAccountStatus
            // copied it into a Success = true DTO that /StripeAccounts/IsSetUp and the StripeOnboarding page
            // hand back as-is. Now: Success = false and a fixed message.
            using var http = new FakeStripeHttp((m, path, b) => (HttpStatusCode.NotFound, StripeErrorJson));

            var result = Service().GetAccountStatus("acct_secret_internal");

            Assert.False(result.Success);
            Assert.Equal(StripeConnectAccountStatus.Disconnected, result.Data);
            Assert.Equal(StripeOnboardingService.AccountStatusErrorMessage, result.ErrorMessage);
            Assert.DoesNotContain("acct_secret_internal", result.ErrorMessage);
            Assert.DoesNotContain(StripeDetail, result.ErrorMessage);
        }

        // Pins the error-path shape: status falls back to Disconnected, nothing throws, a message is present.
        [Fact]
        public void Account_lookup_failure_does_not_throw_and_reports_disconnected()
        {
            using var http = new FakeStripeHttp((m, path, b) => (HttpStatusCode.NotFound, StripeErrorJson));

            var result = Service().GetAccountStatus("acct_missing");

            Assert.Equal(StripeConnectAccountStatus.Disconnected, result.Data);
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        }
    }
}
