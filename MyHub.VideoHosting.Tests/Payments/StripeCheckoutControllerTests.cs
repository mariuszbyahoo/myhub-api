using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.API.DTOs;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.DTOs.Stripe;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // Direct controller tests for the subscription/content checkout orchestration: the payments-disabled
    // gate, the subscription-state routing (already-active 409, scheduled 423, new-session Ok, self-heal
    // reconcile), the content-price reconciliation Conflict, and the status endpoint. Fakes only — no
    // Stripe. ([Authorize] on the controller is declarative and not exercised here.)
    public class StripeCheckoutControllerTests
    {
        private const string Email = "buyer@test.local";
        private static readonly Guid UserId = Guid.Parse("33333333-3333-3333-3333-333333333333");

        private static MyHubUserDto UserWith(string? customerId, bool datesActive, string? hangfireJobId = null)
        {
            var (start, end) = datesActive
                ? (DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(29))
                : (DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(-1));
            return new MyHubUserDto(UserId, Email, "subscriber", true, customerId!, start, end, hangfireJobId);
        }

        private static StripeCheckoutController New(
            FakeCheckout checkout, FakeUserManager users, FakeUsersService usersSvc,
            FakeAddress address, FakeProducts products, FakeContentPrices contentPrices, bool withEmail = true)
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var controller = new StripeCheckoutController(cfg, NullLogger<StripeProductsController>.Instance,
                checkout, users, usersSvc, address, products, contentPrices);

            var claims = withEmail ? new[] { new Claim(ClaimTypes.Email, Email) } : Array.Empty<Claim>();
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } };
            return controller;
        }

        private static StripeCreateSessionRequestDto SessionReq() =>
            new("price_1") { Address = new InvoiceAddressDto() };

        // ---- CreateCheckoutSession ----

        [Fact]
        public async Task CreateSession_503_when_payments_disabled()
        {
            var res = await New(new FakeCheckout { Enabled = false }, new FakeUserManager(), new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());
            Assert.Equal(503, ((ObjectResult)res).StatusCode);
        }

        [Fact]
        public async Task CreateSession_400_when_no_email_claim()
        {
            var res = await New(new FakeCheckout(), new FakeUserManager(), new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices(), withEmail: false).CreateCheckoutSession(SessionReq());
            Assert.IsType<BadRequestObjectResult>(res);
        }

        [Fact]
        public async Task CreateSession_500_when_user_has_no_stripe_customer_id()
        {
            var users = new FakeUserManager { User = UserWith(customerId: null, datesActive: false) };
            var res = await New(new FakeCheckout(), users, new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());
            Assert.Equal(500, ((ObjectResult)res).StatusCode);
        }

        [Fact]
        public async Task CreateSession_409_when_already_actively_subscribed()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: true) };
            var checkout = new FakeCheckout { HasActiveSub = true };
            var res = await New(checkout, users, new FakeUsersService { HasScheduled = false },
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());
            Assert.Equal(409, ((ObjectResult)res).StatusCode);
        }

        [Fact]
        public async Task CreateSession_423_when_a_future_subscription_is_scheduled()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false, hangfireJobId: "job_1") };
            var res = await New(new FakeCheckout { HasActiveSub = false }, users, new FakeUsersService { HasScheduled = true },
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());
            Assert.Equal(423, ((ObjectResult)res).StatusCode);
        }

        [Theory]
        [InlineData(true, "pl")]
        [InlineData(false, null)]   // no language named: the instance default decides later, not the request's fallback
        public async Task CreateSession_passes_the_language_the_buyer_asked_for(bool requested, string? expected)
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var checkout = new FakeCheckout { SessionUrl = "https://checkout/new" };
            var controller = New(checkout, users, new FakeUsersService { HasScheduled = false },
                new FakeAddress { UpsertResult = 1 }, new FakeProducts(), new FakeContentPrices());
            controller.HttpContext.Features.Set<IRequestCultureFeature>(
                new RequestCultureFeature(new RequestCulture("en-US", "pl-PL"), requested ? new CookieRequestCultureProvider() : null));

            Assert.IsType<OkObjectResult>(await controller.CreateCheckoutSession(SessionReq()));

            Assert.Equal(expected, checkout.LastLanguage);
        }

        [Fact]
        public async Task CreateSession_ok_creates_a_session_for_a_fresh_user()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var checkout = new FakeCheckout { HasActiveSub = false, SessionUrl = "https://checkout/new" };
            var res = await New(checkout, users, new FakeUsersService { HasScheduled = false },
                new FakeAddress { UpsertResult = 1 }, new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());

            var ok = Assert.IsType<OkObjectResult>(res);
            Assert.Equal("https://checkout/new", ((StripeCreateSessionResponseDto)ok.Value!).DestinationUrl);
        }

        [Fact]
        public async Task CreateSession_400_when_address_upsert_fails()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var res = await New(new FakeCheckout { HasActiveSub = false }, users, new FakeUsersService { HasScheduled = false },
                new FakeAddress { UpsertResult = 0 }, new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());
            Assert.Equal(400, ((ObjectResult)res).StatusCode);
        }

        [Fact]
        public async Task CreateSession_reconciles_a_missing_grant_to_409()
        {
            // Stripe says active, local dates say inactive -> self-heal path; reconcile succeeds -> 409.
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var checkout = new FakeCheckout { HasActiveSub = true, ReconcileResult = true };
            var res = await New(checkout, users, new FakeUsersService { HasScheduled = false },
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());
            Assert.Equal(409, ((ObjectResult)res).StatusCode);
        }

        [Fact]
        public async Task CreateSession_reconcile_failure_is_400()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var checkout = new FakeCheckout { HasActiveSub = true, ReconcileResult = false };
            var res = await New(checkout, users, new FakeUsersService { HasScheduled = false },
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());
            Assert.Equal(400, ((ObjectResult)res).StatusCode);
        }

        // ---- CreateContentCheckoutSession ----

        [Fact]
        public async Task CreateContentSession_conflict_when_price_is_inactive()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var products = new FakeProducts { Price = new PriceDto("price_1", false, "prod", "pln", 5000, "") };
            var contentPrices = new FakeContentPrices();
            var res = await New(new FakeCheckout(), users, new FakeUsersService(),
                new FakeAddress(), products, contentPrices).CreateContentCheckoutSession(new ContentCheckoutRequestDto { PriceId = "price_1" });

            Assert.IsType<ConflictObjectResult>(res);
            Assert.Equal("price_1", contentPrices.Deactivated);   // local flag flipped
        }

        [Fact]
        public async Task CreateContentSession_ok_when_price_active()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var products = new FakeProducts { Price = new PriceDto("price_1", true, "prod", "pln", 5000, "") };
            var checkout = new FakeCheckout { ContentUrl = "https://checkout/content" };
            var res = await New(checkout, users, new FakeUsersService(),
                new FakeAddress(), products, new FakeContentPrices()).CreateContentCheckoutSession(new ContentCheckoutRequestDto { PriceId = "price_1" });

            var ok = Assert.IsType<OkObjectResult>(res);
            Assert.Equal("https://checkout/content", ((StripeCreateSessionResponseDto)ok.Value!).DestinationUrl);
        }

        [Fact]
        public async Task CreateContentSession_400_on_missing_price_id()
        {
            var res = await New(new FakeCheckout(), new FakeUserManager(), new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateContentCheckoutSession(new ContentCheckoutRequestDto { PriceId = "" });
            Assert.IsType<BadRequestObjectResult>(res);
        }

        [Fact]
        public async Task CreateSession_stripe_error_is_surfaced_as_400()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: true) };
            var checkout = new FakeCheckout { ThrowOnHasActive = new Stripe.StripeException("card_declined") };
            var res = await New(checkout, users, new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateCheckoutSession(SessionReq());
            Assert.Equal(400, ((ObjectResult)res).StatusCode);
        }

        [Fact]
        public async Task CreateContentSession_stripe_error_is_surfaced_as_400()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var products = new FakeProducts { ThrowOnGetPrice = new Stripe.StripeException("no such price") };
            var res = await New(new FakeCheckout(), users, new FakeUsersService(),
                new FakeAddress(), products, new FakeContentPrices()).CreateContentCheckoutSession(new ContentCheckoutRequestDto { PriceId = "price_1" });
            Assert.Equal(400, ((ObjectResult)res).StatusCode);
        }

        // ---- KAN-149: no exception detail reaches the caller ----

        [Fact]
        public async Task Stripe_error_body_is_generic_with_trace_id_and_no_stripe_message()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var products = new FakeProducts { ThrowOnGetPrice = new Stripe.StripeException("No such price: 'price_secret_internal'") };
            var controller = New(new FakeCheckout(), users, new FakeUsersService(),
                new FakeAddress(), products, new FakeContentPrices());

            var res = (ObjectResult)await controller.CreateContentCheckoutSession(new ContentCheckoutRequestDto { PriceId = "price_1" });

            Assert.Equal(400, res.StatusCode);   // status code unchanged
            var body = Assert.IsType<string>(res.Value);
            Assert.StartsWith(StripeCheckoutController.StripeErrorMessage, body);
            Assert.Contains(controller.HttpContext.TraceIdentifier, body);
            Assert.DoesNotContain("price_secret_internal", body);
        }

        [Fact]
        public async Task Unexpected_error_body_is_generic_with_trace_id_and_no_exception_message()
        {
            // The no-customer-id path throws InvalidDataException carrying the user's email.
            var users = new FakeUserManager { User = UserWith(customerId: null, datesActive: false) };
            var controller = New(new FakeCheckout(), users, new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices());

            var res = (ObjectResult)await controller.CreateCheckoutSession(SessionReq());

            Assert.Equal(500, res.StatusCode);   // status code unchanged
            var body = Assert.IsType<string>(res.Value);
            Assert.StartsWith(StripeCheckoutController.UnexpectedErrorMessage, body);
            Assert.Contains(controller.HttpContext.TraceIdentifier, body);
            Assert.DoesNotContain(Email, body);
            Assert.DoesNotContain("StripeCustomerID", body);
        }

        [Fact]
        public async Task Status_stripe_error_body_has_no_stripe_message()
        {
            var controller = New(new FakeCheckout { ThrowOnStatus = new Stripe.StripeException("No such checkout.session: cs_secret") },
                new FakeUserManager(), new FakeUsersService(), new FakeAddress(), new FakeProducts(), new FakeContentPrices());

            var res = (ObjectResult)(await controller.CheckSessionStatus("cs_1")).Result!;

            Assert.Equal(400, res.StatusCode);
            Assert.DoesNotContain("cs_secret", (string)res.Value!);
        }

        // ---- Status ----

        [Fact]
        public async Task Status_stripe_error_is_surfaced_as_400()
        {
            var res = await New(new FakeCheckout { ThrowOnStatus = new Stripe.StripeException("bad session") }, new FakeUserManager(),
                new FakeUsersService(), new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CheckSessionStatus("cs_1");
            Assert.Equal(400, ((ObjectResult)res.Result!).StatusCode);
        }

        [Fact]
        public async Task Status_503_when_disabled_and_ok_when_paid()
        {
            Assert.Equal(503, ((ObjectResult)(await New(new FakeCheckout { Enabled = false }, new FakeUserManager(), new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CheckSessionStatus("cs_1")).Result!).StatusCode);

            var res = await New(new FakeCheckout { Paid = true }, new FakeUserManager(), new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CheckSessionStatus("cs_1");
            Assert.True((bool)((OkObjectResult)res.Result!).Value!);
        }

        // ---- test backfill: content checkout and status edges ----

        [Fact]
        public async Task CreateContentSession_price_unknown_to_stripe_is_deactivated_locally_and_409()
        {
            var users = new FakeUserManager { User = UserWith("cus_1", datesActive: false) };
            var contentPrices = new FakeContentPrices();
            var checkout = new FakeCheckout();
            var res = await New(checkout, users, new FakeUsersService(), new FakeAddress(), new FakeProducts { Price = null },
                contentPrices).CreateContentCheckoutSession(new ContentCheckoutRequestDto { PriceId = "price_gone" });

            Assert.IsType<ConflictObjectResult>(res);
            Assert.Equal("price_gone", contentPrices.Deactivated);
            Assert.Null(checkout.LastContentCheckout);
        }

        [Fact]
        public async Task CreateContentSession_passes_the_buyers_customer_and_the_waiver_flag()
        {
            var users = new FakeUserManager { User = UserWith("cus_9", datesActive: true) };
            var products = new FakeProducts { Price = new PriceDto("price_1", true, "prod", "pln", 5000, "") };
            var checkout = new FakeCheckout { ContentUrl = "https://checkout/content" };
            await New(checkout, users, new FakeUsersService(), new FakeAddress(), products, new FakeContentPrices())
                .CreateContentCheckoutSession(new ContentCheckoutRequestDto { PriceId = "price_1", WaiverAccepted = true });

            Assert.Equal(("price_1", "cus_9", true), checkout.LastContentCheckout);
        }

        [Fact]
        public async Task CreateContentSession_null_body_is_400()
        {
            var res = await New(new FakeCheckout(), new FakeUserManager(), new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CreateContentCheckoutSession(null!);
            Assert.IsType<BadRequestObjectResult>(res);
        }

        [Fact]
        public async Task CreateContentSession_whitespace_price_id_is_400_and_asks_stripe_nothing()
        {
            var products = new FakeProducts { ThrowOnGetPrice = new InvalidOperationException("must not be called") };
            var res = await New(new FakeCheckout(), new FakeUserManager(), new FakeUsersService(),
                new FakeAddress(), products, new FakeContentPrices()).CreateContentCheckoutSession(new ContentCheckoutRequestDto { PriceId = "   " });
            Assert.IsType<BadRequestObjectResult>(res);
        }

        [Fact]
        public async Task Status_of_an_unpaid_session_is_ok_false()
        {
            var res = await New(new FakeCheckout { Paid = false }, new FakeUserManager(), new FakeUsersService(),
                new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CheckSessionStatus("cs_open");
            Assert.False((bool)((OkObjectResult)res.Result!).Value!);
        }

        [Fact]
        public async Task Status_unexpected_error_is_500_with_the_generic_message()
        {
            var res = await New(new FakeCheckout { ThrowOnStatus = new InvalidOperationException("db down") }, new FakeUserManager(),
                new FakeUsersService(), new FakeAddress(), new FakeProducts(), new FakeContentPrices()).CheckSessionStatus("cs_1");

            var result = (ObjectResult)res.Result!;
            Assert.Equal(500, result.StatusCode);
            Assert.StartsWith(StripeCheckoutController.UnexpectedErrorMessage, (string)result.Value!);
            Assert.DoesNotContain("db down", (string)result.Value!);
        }

        // ================= fakes =================

        private sealed class FakeCheckout : ICheckoutService
        {
            public bool Enabled { get; set; } = true;
            public bool HasActiveSub { get; set; }
            public bool ReconcileResult { get; set; }
            public string SessionUrl { get; set; } = "";
            public string ContentUrl { get; set; } = "";
            public bool Paid { get; set; }
            public Exception? ThrowOnHasActive { get; set; }
            public string? LastLanguage { get; private set; }
            public Exception? ThrowOnStatus { get; set; }

            public bool PaymentsEnabled => Enabled;
            public Task<bool> HasUserActiveSubscription(string customerId) => ThrowOnHasActive != null ? throw ThrowOnHasActive : Task.FromResult(HasActiveSub);
            public Task<bool> ReconcileSubscriptionDatesFromStripe(string customerId) => Task.FromResult(ReconcileResult);
            public Task<string> CreateNewSession(string priceId, string stripeCustomerId, bool HasDeclinedCoolingOffPeriod = false, string? language = null) { LastLanguage = language; return Task.FromResult(SessionUrl); }
            public (string PriceId, string CustomerId, bool WaiverAccepted)? LastContentCheckout;
            public Task<string> CreateOneTimeContentCheckout(string priceId, string stripeCustomerId, bool waiverAccepted = false)
            { LastContentCheckout = (priceId, stripeCustomerId, waiverAccepted); return Task.FromResult(ContentUrl); }
            public Task<bool> IsSessionPaymentPaid(string sessionId) => ThrowOnStatus != null ? throw ThrowOnStatus : Task.FromResult(Paid);
            public string CreateDeferredSubscription(string customerId, string priceId, TimeSpan TrialPeriod) => throw new NotImplementedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc) => throw new NotImplementedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc, string? language) => throw new NotImplementedException();
            public Task<bool> RefundCanceledOrder(string userId) => throw new NotImplementedException();
            public Task<bool> RefundPayment(string paymentReference) => throw new NotImplementedException();
            public Task<bool> CancelSubscription(string userId) => throw new NotImplementedException();
        }

        private sealed class FakeUsersService : IUsersService
        {
            public bool HasScheduled { get; set; }
            public bool HasUserAScheduledSubscription(string hangfireJobId) => HasScheduled;
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public Task<MyHubUserDto> GetUserById(string userId) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
            public Task<bool> DeleteBackgroundJobForUser(string userId) => throw new NotImplementedException();
            public Task<bool> ResetSubscriptionDates(string customerId) => throw new NotImplementedException();
            public Task<System.IO.MemoryStream> GenerateExcelFile(IEnumerable<MyHubUserDto> users) => throw new NotImplementedException();
        }

        private sealed class FakeAddress : IAddressService
        {
            public int UpsertResult { get; set; } = 1;
            public Task<int> UpsertAddress(InvoiceAddressDto address) => Task.FromResult(UpsertResult);
            public Task<InvoiceAddressDto?> GetAddress(string userId) => throw new NotImplementedException();
        }

        private sealed class FakeProducts : IStripeProductsService
        {
            public PriceDto? Price;
            public Exception? ThrowOnGetPrice { get; set; }
            public Task<PriceDto> GetPriceById(string priceId) => ThrowOnGetPrice != null ? throw ThrowOnGetPrice : Task.FromResult(Price!);
            public Task<SubscriptionPlanDto> UpsertStripeProduct(string n, string d) => throw new NotImplementedException();
            public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
            public Task<IList<PriceDto>> GetStripePrices(string productId) => throw new NotImplementedException();
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> TogglePriceState(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
        }

        private sealed class FakeContentPrices : IContentPriceRepository
        {
            public string? Deactivated;
            public Task<bool> DeactivateByStripePriceId(string stripePriceId) { Deactivated = stripePriceId; return Task.FromResult(true); }
            public Task<Guid> AddContentPrice(string stripePriceId, ContentTargetType t, Guid id, long? amount, string currency) => throw new NotImplementedException();
            public Task<List<string>> DeactivateForTarget(ContentTargetType t, Guid id) => throw new NotImplementedException();
            public Task<System.Collections.Generic.List<string>> ReplaceActiveForTarget(ContentTargetType t, Guid id, string stripePriceId, long? amount, string currency) => throw new NotImplementedException();
            public Task<ContentPriceInfo?> GetActiveByStripePriceId(string stripePriceId) => throw new NotImplementedException();
            public Task<ContentPriceInfo?> GetActiveForTarget(ContentTargetType t, Guid id) => throw new NotImplementedException();
        }

        // Only FindByEmailAsync is used by the controller; the remaining 39 members throw.
        private sealed class FakeUserManager : IMyHubUserManager
        {
            public MyHubUserDto? User;
            public Task<MyHubUserDto?> FindByEmailAsync(string email) => Task.FromResult(User);

            public Task<IdentityResult> CreateAsync(MyHubUserDto user, string password) => throw new NotImplementedException();
            public Task<IdentityResult> AddToRoleAsync(MyHubUserDto user, string role) => throw new NotImplementedException();
            public Task<IList<string>> GetRolesAsync(MyHubUserDto user) => throw new NotImplementedException();
            public string? GetUserId(ClaimsPrincipal principal) => throw new NotImplementedException();
            public Task<MyHubUserDto?> FindByIdAsync(string id) => throw new NotImplementedException();
            public Task<MyHubUserDto> GetUserAsync(ClaimsPrincipal principal) => throw new NotImplementedException();
            public Task<IdentityResult> SetUserNameAsync(MyHubUserDto user, string userName) => throw new NotImplementedException();
            public bool GetManagerSupportsUserEmail() => throw new NotImplementedException();
            public Task<string> GenerateChangeEmailTokenAsync(MyHubUserDto user, string newEmail) => throw new NotImplementedException();
            public Task<string> GenerateEmailConfirmationTokenAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<string?> GetEmailAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> ConfirmEmailAsync(MyHubUserDto user, string token) => throw new NotImplementedException();
            public Task<IdentityResult> ChangeEmailAsync(MyHubUserDto user, string newEmail, string token) => throw new NotImplementedException();
            public Task<bool> IsEmailConfirmedAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<string> GeneratePasswordResetTokenAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<bool> HasPasswordAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> ChangePasswordAsync(MyHubUserDto user, string currentPassword, string newPassword) => throw new NotImplementedException();
            public Task<bool> CheckPasswordAsync(MyHubUserDto user, string password) => throw new NotImplementedException();
            public Task<IdentityResult> ValidatePasswordAsync(string email, string password) => throw new NotImplementedException();
            public Task<int> CountRecoveryCodesAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> ResetAuthenticatorKeyAsync(MyHubUserDto user) => throw new NotImplementedException();
            public string GetAuthenticatorTokenProvider() => throw new NotImplementedException();
            public Task<string?> GetAuthenticatorKeyAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<bool> VerifyTwoFactorTokenAsync(MyHubUserDto user, string tokenProvider, string token) => throw new NotImplementedException();
            public Task<bool> GetTwoFactorEnabledAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IEnumerable<string>?> GenerateNewTwoFactorRecoveryCodesAsync(MyHubUserDto user, int number) => throw new NotImplementedException();
            public Task<IdentityResult> SetTwoFactorEnabledAsync(MyHubUserDto user, bool enabled) => throw new NotImplementedException();
            public Task<IdentityResult> DeleteAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> RemoveLoginAsync(MyHubUserDto user, string loginProvider, string providerKey) => throw new NotImplementedException();
            public Task<IList<UserLoginInfo>> GetLoginsAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<string?> GetPhoneNumberAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> SetPhoneNumberAsync(MyHubUserDto user, string phoneNumber) => throw new NotImplementedException();
            public Task<string> GetUserIdAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<string> GetUserNameAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> AddLoginAsync(MyHubUserDto user, ExternalLoginInfo externalLoginInfo) => throw new NotImplementedException();
            public Task<IdentityResult> ResetPasswordAsync(MyHubUserDto user, string token, string newPassword) => throw new NotImplementedException();
            public string? GetUserName(ClaimsPrincipal claimsPrincipal) => throw new NotImplementedException();
            public Task<string> GetPasswordHashAsync(MyHubUserDto user) => throw new NotImplementedException();
            public Task<IdentityResult> RemoveFromRoleAsync(MyHubUserDto user, string roleName) => throw new NotImplementedException();
            public Task<Dictionary<string, string>> GetPersonalDataDictionaryToDownload(MyHubUserDto user) => throw new NotImplementedException();
        }
    }
}
