using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Email;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Infrastructure;
using MyHub.VideoHosting.Infrastructure.ServiceCollectionExtension;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// KAN-205: InvoiceService had no tests at all. These run the REAL PDF generation (PDFsharp + the
    /// shipped GlacialIndifference fonts) for the two shapes the platform invoices — a subscription
    /// renewal (23% VAT merchant) and a one-time amount (VAT-exempt merchant) — and assert: a real PDF is
    /// produced, exactly one invoice number is allocated and it is the one on the document/attachment,
    /// and nothing throws. The invoice-number repository (Postgres) and SMTP are faked; Stripe never
    /// enters this path (ProcessInvoice only receives the amount the webhook already settled).
    /// </summary>
    public class InvoiceServiceTests
    {
        static InvoiceServiceTests()
        {
            // PDFsharp's font resolver is a process-wide static that may be set only once. Production sets
            // it to FileFontResolver in ServiceCollectionExtension; reuse its face mapping, but read the
            // font files from the test output dir rather than the process CWD.
            if (GlobalFontSettings.FontResolver == null)
                GlobalFontSettings.FontResolver = new OutputDirFontResolver();
        }

        private static MerchantDto Merchant(bool vatExempt) =>
            new MerchantDto(1, "Merchant sp. z o.o.", "PL0000000000", "Street", "1", 4, "00-001", "Warsaw", "Poland", vatExempt);

        // Polish diacritics on purpose: the buyer's real address is rendered with the shipped font.
        private static InvoiceAddressDto Address() =>
            new InvoiceAddressDto(Guid.NewGuid(), "Zażółć", "Gęślą-Jaźń", "Świętokrzyska", "2", null, "00-002", "Łódź", "Polska", "user-id");

        private static InvoiceService Service(FakeInvoiceNums nums, ILogger<IInvoiceService>? logger = null) =>
            new InvoiceService(nums, logger ?? NullLogger<IInvoiceService>.Instance);

        private static PdfDocument Open(byte[] bytes) =>
            PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);

        private static void AssertIsPdf(byte[] bytes)
        {
            Assert.NotNull(bytes);
            Assert.True(bytes.Length > 1000, $"PDF suspiciously small: {bytes.Length} bytes");
            Assert.Equal("%PDF-", Encoding.ASCII.GetString(bytes, 0, 5));
        }

        [Fact]
        public async Task Subscription_renewal_invoice_is_a_one_page_pdf_carrying_the_allocated_number()
        {
            var nums = new FakeInvoiceNums("01112026/1");

            var invoice = await Service(nums).GenerateInvoicePdf(4900m, "PLN", Address(), Merchant(vatExempt: false));

            Assert.NotNull(invoice);
            Assert.Equal(1, nums.Calls);   // exactly one number allocated per invoice
            Assert.Equal("01112026/1", invoice.InvoiceNumber);
            Assert.Equal("01112026/1.pdf", invoice.FileNameWithExtension);
            AssertIsPdf(invoice.FileData);
            using var pdf = Open(invoice.FileData);
            Assert.Equal(1, pdf.PageCount);
            Assert.Equal("Faktura VAT nr. 01112026/1", pdf.Info.Title);
        }

        [Fact]
        public async Task One_time_purchase_amount_from_a_VAT_exempt_merchant_produces_a_valid_pdf()
        {
            var nums = new FakeInvoiceNums("01112026/2");

            // An odd, non-round one-time price (19.99) so the minor-unit -> major-unit split is exercised.
            var invoice = await Service(nums).GenerateInvoicePdf(1999m, "PLN", Address(), Merchant(vatExempt: true));

            Assert.Equal(1, nums.Calls);
            Assert.Equal("01112026/2", invoice.InvoiceNumber);
            AssertIsPdf(invoice.FileData);
            using var pdf = Open(invoice.FileData);
            Assert.Equal(1, pdf.PageCount);
            Assert.Equal("Faktura VAT nr. 01112026/2", pdf.Info.Title);
        }

        [Fact]
        public async Task Each_invoice_allocates_its_own_number()
        {
            var nums = new FakeInvoiceNums("01112026/1", "01112026/2");
            var svc = Service(nums);

            var first = await svc.GenerateInvoicePdf(4900m, "PLN", Address(), Merchant(false));
            var second = await svc.GenerateInvoicePdf(4900m, "PLN", Address(), Merchant(false));

            Assert.Equal(2, nums.Calls);
            Assert.NotEqual(first.InvoiceNumber, second.InvoiceNumber);
        }

        [Fact]
        public async Task A_number_allocation_failure_propagates_and_produces_no_invoice()
        {
            // The caller (StripeMessageReceiver) owns the swallow-and-log; the service must not invent a number.
            var nums = new FakeInvoiceNums(new InvalidOperationException("duplicate key"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Service(nums).GenerateInvoicePdf(4900m, "PLN", Address(), Merchant(false)));
        }

        // ── The issuer ("Wystawione przez"): the instance's own company, whatever the payment mode ──

        [Fact]
        public void The_issuer_is_the_merchant()
        {
            Assert.Equal(new[] { "Merchant sp. z o.o.", "Street 1 lok. 4", "00-001 Warsaw", "Poland", "NIP PL0000000000" },
                InvoiceService.IssuerLines(Merchant(vatExempt: false)));
        }

        [Theory]
        [InlineData("CompanyName")]
        [InlineData("CompanyTaxId")]
        [InlineData("Street")]
        [InlineData("HouseNo")]
        [InlineData("PostCode")]
        [InlineData("City")]
        [InlineData("Country")]
        public async Task Incomplete_merchant_details_mean_no_invoice_and_an_error(string field)
        {
            var nums = new FakeInvoiceNums("01112026/4");
            var logger = new ListLogger();
            var merchant = Merchant(false);
            typeof(MerchantDto).GetProperty(field)!.SetValue(merchant, " ");

            var invoice = await Service(nums, logger).GenerateInvoicePdf(4900m, "PLN", Address(), merchant);

            Assert.Null(invoice);
            Assert.Equal(0, nums.Calls);   // no gap in the numbering
            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(field));
        }

        // ── End-to-end through the consumer's invoice step, with the REAL InvoiceService ──────────
        // ProcessInvoice is what both the renewal (invoice.payment_succeeded) and the subscription order
        // (checkout.session.completed) call; the existing ProcessInvoiceTests / SubscriptionRenewalInvoiceTests
        // fake IInvoiceService, so this is the only test where a real PDF reaches the (faked) mailer.

        [Fact]
        public async Task Renewal_invoice_step_mails_the_real_pdf_to_the_buyer()
        {
            var nums = new FakeInvoiceNums("01112026/7");
            var emails = new CapturingEmailService();
            var buyer = new MyHubUserDto(Guid.NewGuid(), "buyer@example.test", "User", true, "cus_test",
                DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddMonths(1), null, Address());

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddScoped<IUsersRepository>(_ => new SingleUserRepository(buyer));
            services.AddScoped<IMerchantRepository>(_ => new SingleMerchantRepository(Merchant(false)));
            services.AddScoped<IInvoiceNumsRepository>(_ => nums);
            services.AddSingleton<ISettingsService>(new FixedSettingsService());
            services.AddScoped<IInvoiceService, InvoiceService>();
            services.AddScoped<IEmailService>(_ => emails);
            var provider = services.BuildServiceProvider();
            var receiver = new StripeMessageReceiver(new ThrowingBackgroundJobClient(), provider.GetRequiredService<IServiceScopeFactory>(),
                new ConfigurationBuilder().Build(), NullLogger<StripeMessageReceiver>.Instance);

            await receiver.ProcessInvoice("cus_test", 4900m, "pln");

            Assert.Equal(1, nums.Calls);
            Assert.Equal(1, emails.Calls);
            Assert.Equal("buyer@example.test", emails.LastRecipient);
            Assert.Equal("01112026/7", emails.LastInvoiceNo);
            Assert.NotNull(emails.LastAttachment);
            AssertIsPdf(emails.LastAttachment!.FileData);
        }

        // ── fakes ─────────────────────────────────────────────────────────────────────────────────

        private sealed class OutputDirFontResolver : IFontResolver
        {
            private readonly FileFontResolver _production = new();
            public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic) =>
                _production.ResolveTypeface(familyName, isBold, isItalic);
            public byte[]? GetFont(string faceName) =>
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, faceName));
        }

        private sealed class ListLogger : ILogger<IInvoiceService>
        {
            public List<(LogLevel Level, string Message)> Entries { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Entries.Add((logLevel, formatter(state, exception)));
        }

        private sealed class FakeInvoiceNums : IInvoiceNumsRepository
        {
            private readonly Queue<string> _numbers;
            private readonly Exception? _failure;
            public int Calls { get; private set; }
            public FakeInvoiceNums(params string[] numbers) => _numbers = new Queue<string>(numbers);
            public FakeInvoiceNums(Exception failure) { _numbers = new Queue<string>(); _failure = failure; }
            public Task<string> GetNewNumber()
            {
                Calls++;
                if (_failure != null) throw _failure;
                return Task.FromResult(_numbers.Dequeue());
            }
        }

        private sealed class CapturingEmailService : IEmailService
        {
            public int Calls { get; private set; }
            public string? LastRecipient { get; private set; }
            public string? LastInvoiceNo { get; private set; }
            public Attachement? LastAttachment { get; private set; }
            public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null)
            {
                Calls++;
                LastRecipient = recipientEmail;
                LastInvoiceNo = invoiceNo;
                LastAttachment = attachment;
                return Task.FromResult(true);
            }
            public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName) => throw new NotImplementedException();
            public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink) => throw new NotImplementedException();
            public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink) => throw new NotImplementedException();
            public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink) => throw new NotImplementedException();
        }

        private sealed class SingleUserRepository : IUsersRepository
        {
            private readonly MyHubUserDto _user;
            public SingleUserRepository(MyHubUserDto user) => _user = user;
            public Task<MyHubUserDto> GetUserByStripeCustomerId(string stripeCustomerId) => Task.FromResult(_user);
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

        private sealed class SingleMerchantRepository : IMerchantRepository
        {
            private readonly MerchantDto _merchant;
            public SingleMerchantRepository(MerchantDto merchant) => _merchant = merchant;
            public Task<MerchantDto?> GetMerchant() => Task.FromResult<MerchantDto?>(_merchant);
            public Task<int> AddMerchant(MerchantDto newMerchant) => throw new NotImplementedException();
            public Task<int> UpdateMerchant(MerchantDto newMerchant) => throw new NotImplementedException();
        }

        private sealed class ThrowingBackgroundJobClient : IBackgroundJobClient
        {
            public string Create(Job job, IState state) => throw new NotImplementedException();
            public bool ChangeState(string jobId, IState state, string expectedState) => throw new NotImplementedException();
        }
    }
}
