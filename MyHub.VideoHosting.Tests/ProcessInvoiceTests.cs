using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.DTOs.Email;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// KAN-101: ProcessInvoice logged "aborting invoice generation" when the buyer or merchant was
    /// missing, but a NULL user (no row for the Stripe customer) fell through and threw an NRE that
    /// both callers then swallowed. Every missing-input case must now log and return cleanly, and the
    /// happy path must still generate and send the invoice.
    /// </summary>
    public class ProcessInvoiceTests
    {
        private static MerchantDto Merchant() =>
            new MerchantDto(1, "Merchant sp. z o.o.", "PL0000000000", "Street", "1", null, "00-001", "Warsaw", "Poland", false);

        private static MyHubUserDto Buyer(InvoiceAddressDto? address) =>
            new MyHubUserDto(Guid.NewGuid(), "buyer@example.test", "User", true, "cus_test",
                DateTime.UtcNow.AddYears(-1), DateTime.UtcNow.AddYears(-1), null, address);

        private static InvoiceAddressDto Address() =>
            new InvoiceAddressDto(Guid.NewGuid(), "Jan", "Kowalski", "Street", "2", null, "00-002", "Warsaw", "Poland", "user-id");

        private static (StripeMessageReceiver receiver, FakeInvoiceService invoices, FakeEmailService emails) Build(
            MyHubUserDto? user, MerchantDto? merchant, MyHubSettingsModel? settings = null)
        {
            var invoices = new FakeInvoiceService();
            var emails = new FakeEmailService();
            var services = new ServiceCollection();
            services.AddScoped<IUsersRepository>(_ => new FakeUsersRepository(user));
            services.AddScoped<IMerchantRepository>(_ => new FakeMerchantRepository(merchant));
            services.AddScoped<IInvoiceService>(_ => invoices);
            services.AddScoped<IEmailService>(_ => emails);
            services.AddSingleton<ISettingsService>(new FixedSettingsService(settings));
            var provider = services.BuildServiceProvider();

            var receiver = new StripeMessageReceiver(new FakeBackgroundJobClient(), provider.GetRequiredService<IServiceScopeFactory>(),
                new ConfigurationBuilder().Build(), NullLogger<StripeMessageReceiver>.Instance);
            return (receiver, invoices, emails);
        }

        [Fact]
        public async Task Null_user_with_a_merchant_returns_without_throwing_or_invoicing()
        {
            var (receiver, invoices, emails) = Build(user: null, merchant: Merchant());

            await receiver.ProcessInvoice("cus_missing", 4900, "pln");   // used to throw NullReferenceException

            Assert.Equal(0, invoices.Calls);
            Assert.Equal(0, emails.Calls);
        }

        [Fact]
        public async Task User_without_an_address_returns_without_throwing_or_invoicing()
        {
            var (receiver, invoices, emails) = Build(Buyer(address: null), Merchant());

            await receiver.ProcessInvoice("cus_test", 4900, "pln");

            Assert.Equal(0, invoices.Calls);
            Assert.Equal(0, emails.Calls);
        }

        [Fact]
        public async Task Missing_merchant_returns_without_throwing_or_invoicing()
        {
            var (receiver, invoices, emails) = Build(Buyer(Address()), merchant: null);

            await receiver.ProcessInvoice("cus_test", 4900, "pln");

            Assert.Equal(0, invoices.Calls);
            Assert.Equal(0, emails.Calls);
        }

        [Fact]
        public async Task User_with_an_address_and_a_merchant_generates_and_sends_the_invoice()
        {
            var buyer = Buyer(Address());
            var (receiver, invoices, emails) = Build(buyer, Merchant());

            await receiver.ProcessInvoice("cus_test", 4900, "pln");

            Assert.Equal(1, invoices.Calls);
            Assert.Equal(1, emails.Calls);
            Assert.Equal(buyer.UserEmail, emails.LastRecipient);
            Assert.Equal(FakeInvoiceService.InvoiceNumber, emails.LastInvoiceNo);
        }

        [Fact]
        public async Task No_invoice_from_the_service_means_no_email()
        {
            // Incomplete merchant details: InvoiceService logs and returns nothing.
            var (receiver, invoices, emails) = Build(Buyer(Address()), Merchant());
            invoices.Result = null;

            await receiver.ProcessInvoice("cus_test", 4900, "pln");

            Assert.Equal(1, invoices.Calls);
            Assert.Equal(0, emails.Calls);
        }

        [Theory]
        [InlineData("pl", "en", "en", "pl")]      // the buyer's own language wins
        [InlineData("en", "pl", "pl", "en")]
        [InlineData(null, "pl", "en", "pl")]      // unknown: the language the instance's SPA starts in
        [InlineData(null, null, "pl", "pl")]      // not branded: the instance's content default
        [InlineData("not a code", "pl", "en", "pl")]
        public async Task The_invoice_mail_uses_the_buyers_language_else_the_instance_default(
            string? buyer, string? branding, string content, string expected)
        {
            var settings = new MyHubSettingsModel { DefaultLanguage = content, Branding = new BrandingModel { DefaultLanguage = branding } };
            var (receiver, _, emails) = Build(Buyer(Address()), Merchant(), settings);

            await receiver.ProcessInvoice("cus_test", 4900, "pln", buyer);

            Assert.Equal(expected, emails.LastLanguage);
        }

        // ── minimal fakes ─────────────────────────────────────────────────────────────────────────
        private class FakeUsersRepository : IUsersRepository
        {
            private readonly MyHubUserDto? _user;
            public FakeUsersRepository(MyHubUserDto? user) => _user = user;
            public Task<MyHubUserDto> GetUserByStripeCustomerId(string stripeCustomerId) => Task.FromResult(_user!);
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public MyHubUserDto? AssignHangfireJobIdToUser(string stripeCustomerId, string jobId) => throw new NotImplementedException();
            public Task<MyHubUserDto> GetUserById(string userId) => throw new NotImplementedException();
            public bool ChangeSubscriptionEndDateUTC(string customerId, DateTime endDateUtc) => throw new NotImplementedException();
            public bool ChangeSubscriptionDatesUTC(string customerId, DateTime startDateUtc, DateTime endDateUtc, bool addDelayForSubscriptions = true) => throw new NotImplementedException();
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<bool> IsUserAdmin(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
        }

        private class FakeMerchantRepository : IMerchantRepository
        {
            private readonly MerchantDto? _merchant;
            public FakeMerchantRepository(MerchantDto? merchant) => _merchant = merchant;
            public Task<MerchantDto?> GetMerchant() => Task.FromResult(_merchant);
            public Task<int> AddMerchant(MerchantDto newMerchant) => throw new NotImplementedException();
            public Task<int> UpdateMerchant(MerchantDto newMerchant) => throw new NotImplementedException();
        }

        private class FakeInvoiceService : IInvoiceService
        {
            public const string InvoiceNumber = "FV/1/2026";
            public int Calls { get; private set; }
            public Attachement? Result { get; set; } = new Attachement(InvoiceNumber, new byte[] { 1 });
            public Task<Attachement?> GenerateInvoicePdf(decimal amount, string currency, InvoiceAddressDto buyerAddress, MerchantDto merchant)
            {
                Calls++;
                return Task.FromResult(Result);
            }
        }

        private class FakeEmailService : IEmailService
        {
            public int Calls { get; private set; }
            public string? LastRecipient { get; private set; }
            public string? LastInvoiceNo { get; private set; }
            public string? LastLanguage { get; private set; }
            public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null)
            {
                Calls++;
                LastRecipient = recipientEmail;
                LastInvoiceNo = invoiceNo;
                LastLanguage = language;
                return Task.FromResult(true);
            }
            public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName) => throw new NotImplementedException();
            public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink) => throw new NotImplementedException();
            public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink) => throw new NotImplementedException();
            public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink) => throw new NotImplementedException();
        }

        private class FakeBackgroundJobClient : IBackgroundJobClient
        {
            public string Create(Job job, IState state) => throw new NotImplementedException();
            public bool ChangeState(string jobId, IState state, string expectedState) => throw new NotImplementedException();
        }
    }
}
