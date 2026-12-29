using MyHub.StripeEvents.DTOs;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Email;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using static MyHub.VideoHosting.Tests.StripeWebhookFailLoudTests;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// KAN-102: on invoice.payment_succeeded the invoice was generated and e-mailed BEFORE the
    /// consumer checked whether ChangeSubscriptionDatesUTC changed anything, so a redelivery of an
    /// already-applied renewal (dates already current, 0 rows updated) e-mailed a duplicate invoice.
    /// The invoice path must now run only when the dates write actually applied the period, and an
    /// invoice failure must still never fail the billing event.
    /// </summary>
    public class SubscriptionRenewalInvoiceTests
    {
        private static PaymentWebhookEvent RenewalEvent() => new PaymentWebhookEvent
        {
            Type = PaymentEventType.SubscriptionRenewed,
            RawType = "invoice.payment_succeeded",
            AccountId = "acct_test",
            CustomerId = "cus_test",
            SubscriptionId = "sub_test",
            AmountPaid = 4900,
            Currency = "pln",
            Metadata = new Dictionary<string, string> { [InvoiceLanguage.MetadataKey] = "pl" },
        };

        private static SubscriptionPeriod Period() => new SubscriptionPeriod
        {
            SubscriptionId = "sub_test",
            CurrentPeriodStart = DateTime.UtcNow.AddDays(-1),
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
        };

        private static MyHubUserDto Subscriber() =>
            new MyHubUserDto(Guid.NewGuid(), "buyer@example.test", "User", true, "cus_test",
                DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddMonths(1), null,
                new InvoiceAddressDto(Guid.NewGuid(), "Jan", "Kowalski", "Street", "2", null, "00-002", "Warsaw", "Poland", "user-id"));

        private static MerchantDto Merchant() =>
            new MerchantDto(1, "Merchant sp. z o.o.", "PL0000000000", "Street", "1", null, "00-001", "Warsaw", "Poland", false);

        // Drives a renewal through the MassTransit test harness and returns whether it was acked
        // (consumed with no fault). The fakes record whether the invoice path ran.
        private static async Task<bool> ConsumeRenewal(bool datesChanged, FakeMerchantRepository merchants,
            FakeInvoiceService invoices, FakeEmailService emails)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton<IBackgroundJobClient>(new FakeBackgroundJobClient());
            services.AddScoped<IPaymentProvider>(_ => new FakePaymentProvider(RenewalEvent(), Period()));
            services.AddScoped<IUsersRepository>(_ => new RenewalUsersRepository(Subscriber(), datesChanged));
            services.AddScoped<ISubscriptionPlanService>(_ => new FakeSubscriptionPlanService());
            services.AddScoped<IMerchantRepository>(_ => merchants);
            services.AddScoped<IInvoiceService>(_ => invoices);
            services.AddScoped<IEmailService>(_ => emails);
            services.AddSingleton<ISettingsService>(new FixedSettingsService());
            services.AddMassTransitTestHarness(x => x.AddConsumer<StripeMessageReceiver>());

            var provider = services.BuildServiceProvider();
            var harness = provider.GetRequiredService<ITestHarness>();
            await harness.Start();
            try
            {
                await harness.Bus.Publish(new StripeEventDTO { StripeSignature = "sig", JsonRequestBody = "{}" });
                return await harness.Consumed.Any<StripeEventDTO>(x => x.Exception == null);
            }
            finally
            {
                await harness.Stop();
            }
        }

        [Fact]
        public async Task Renewal_that_applies_the_period_generates_and_sends_the_invoice()
        {
            var merchants = new FakeMerchantRepository(Merchant());
            var invoices = new FakeInvoiceService();
            var emails = new FakeEmailService();

            Assert.True(await ConsumeRenewal(datesChanged: true, merchants, invoices, emails));

            Assert.Equal(1, merchants.Calls);
            Assert.Equal(1, invoices.Calls);
            Assert.Equal(1, emails.Calls);
            Assert.Equal("pl", emails.LastLanguage);
        }

        [Fact]
        public async Task Redelivered_renewal_with_dates_already_current_acks_without_invoicing()
        {
            var merchants = new FakeMerchantRepository(Merchant());
            var invoices = new FakeInvoiceService();
            var emails = new FakeEmailService();

            Assert.True(await ConsumeRenewal(datesChanged: false, merchants, invoices, emails));

            // ProcessInvoice was never entered — not merely aborted inside it.
            Assert.Equal(0, merchants.Calls);
            Assert.Equal(0, invoices.Calls);
            Assert.Equal(0, emails.Calls);
        }

        [Fact]
        public async Task Invoice_failure_is_logged_and_the_renewal_still_acks()
        {
            var merchants = new FakeMerchantRepository(Merchant());
            var invoices = new FakeInvoiceService(new InvalidOperationException("PDF generation failed"));
            var emails = new FakeEmailService();

            Assert.True(await ConsumeRenewal(datesChanged: true, merchants, invoices, emails));

            Assert.Equal(1, invoices.Calls);
            Assert.Equal(0, emails.Calls);
        }

        // ── minimal fakes ─────────────────────────────────────────────────────────────────────────
        private class RenewalUsersRepository : IUsersRepository
        {
            private readonly MyHubUserDto _user;
            private readonly bool _datesChanged;
            public RenewalUsersRepository(MyHubUserDto user, bool datesChanged) { _user = user; _datesChanged = datesChanged; }
            public Task<MyHubUserDto> GetUserByStripeCustomerId(string stripeCustomerId) => Task.FromResult(_user);
            public bool ChangeSubscriptionDatesUTC(string customerId, DateTime startDateUtc, DateTime endDateUtc, bool addDelayForSubscriptions = true) => _datesChanged;
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public MyHubUserDto? AssignHangfireJobIdToUser(string stripeCustomerId, string jobId) => throw new NotImplementedException();
            public Task<MyHubUserDto> GetUserById(string userId) => throw new NotImplementedException();
            public bool ChangeSubscriptionEndDateUTC(string customerId, DateTime endDateUtc) => throw new NotImplementedException();
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<bool> IsUserAdmin(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
        }

        // Counts GetMerchant: it is the first thing ProcessInvoice does, so it marks entry into the
        // invoice path independently of whether generation then succeeds.
        private class FakeMerchantRepository : IMerchantRepository
        {
            private readonly MerchantDto? _merchant;
            public int Calls { get; private set; }
            public FakeMerchantRepository(MerchantDto? merchant) => _merchant = merchant;
            public Task<MerchantDto?> GetMerchant() { Calls++; return Task.FromResult(_merchant); }
            public Task<int> AddMerchant(MerchantDto newMerchant) => throw new NotImplementedException();
            public Task<int> UpdateMerchant(MerchantDto newMerchant) => throw new NotImplementedException();
        }

        private class FakeInvoiceService : IInvoiceService
        {
            private readonly Exception? _failure;
            public int Calls { get; private set; }
            public FakeInvoiceService(Exception? failure = null) => _failure = failure;
            public Task<Attachement?> GenerateInvoicePdf(decimal amount, string currency, InvoiceAddressDto buyerAddress, MerchantDto merchant)
            {
                Calls++;
                if (_failure != null) throw _failure;
                return Task.FromResult<Attachement?>(new Attachement("FV/1/2026", new byte[] { 1 }));
            }
        }

        private class FakeEmailService : IEmailService
        {
            public string? LastLanguage { get; private set; }
            public int Calls { get; private set; }
            public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null)
            {
                Calls++;
                LastLanguage = language;
                return Task.FromResult(true);
            }
            public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName) => throw new NotImplementedException();
            public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink) => throw new NotImplementedException();
            public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink) => throw new NotImplementedException();
            public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink) => throw new NotImplementedException();
        }
    }
}
