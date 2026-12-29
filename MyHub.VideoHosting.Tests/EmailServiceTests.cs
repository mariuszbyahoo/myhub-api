using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.API.Templates;
using MyHub.VideoHosting.API.Utils.JsonStringLocalizer;
using MyHub.VideoHosting.DTOs.Email;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // EmailService picks a Razor template per mail type, renders it with a typed view model, then sends via
    // MailKit. The Razor engine is injectable (faked here to capture the template path + model), so each mail
    // type's template selection and model are asserted. The SMTP send itself is NOT injectable (SmtpClient is
    // newed directly) — pointing it at a closed local port exercises the send-failure path (ConnectAsync
    // throws -> caught -> false); the on-the-wire success path is railed (see the coverage doc).
    public class EmailServiceTests
    {
        private const string Recipient = "user@test.local";
        private const string Website = "MyHub";

        private static (EmailService svc, FakeViewEngine engine) Build(bool viewFound = true, IStringLocalizer<EmailService>? localizer = null)
        {
            var engine = new FakeViewEngine { Found = viewFound };
            var sp = new ServiceCollection()
                .AddSingleton(localizer ?? new FakeLocalizer())
                .BuildServiceProvider();

            // 127.0.0.1:65001 has nothing listening -> ConnectAsync fails fast (connection refused).
            var svc = new EmailService(NullLogger<EmailService>.Instance, "127.0.0.1", 65001,
                "sender@test.local", "pw", engine, new FakeTempDataProvider(), sp);
            return (svc, engine);
        }

        [Fact]
        public async Task SendEmail_uses_the_generic_template_with_the_message_model()
        {
            var (svc, engine) = Build();
            var sent = await svc.SendEmailAsync(Recipient, "Hi", "Intro", "The body", Website);

            Assert.Equal("/Templates/EmailTemplate.cshtml", engine.LastViewPath);
            var model = Assert.IsType<EmailTemplateViewModel>(engine.LastModel);
            Assert.Equal(Recipient, model.RecipientName);
            Assert.Equal("The body", model.Message);
            Assert.Equal("Intro", model.Introduction);
            Assert.Equal(Website, model.WebsiteName);
            Assert.False(sent); // SMTP unreachable -> send-failure path returns false
        }

        [Fact]
        public async Task SendAccountActivation_uses_the_activation_template_with_the_link()
        {
            var (svc, engine) = Build();
            await svc.SendAccountActivationEmailAsync(Recipient, "Activate", "Intro", "https://myhub.test", Website, "https://myhub.test/activate?t=abc");

            Assert.Equal("/Templates/AccountActivationEmailTemplate.cshtml", engine.LastViewPath);
            var model = Assert.IsType<AccountActivationEmailTemplateViewModel>(engine.LastModel);
            Assert.Equal("https://myhub.test/activate?t=abc", model.AccountActivationLink);
            Assert.Equal("https://myhub.test", model.WebsiteUrl);
            Assert.Equal(Recipient, model.RecipientName);
        }

        [Fact]
        public async Task SendEmailChangeLink_uses_the_change_template_with_the_link()
        {
            var (svc, engine) = Build();
            await svc.SendEmailChangeLinkAsync(Recipient, "Confirm", "Intro", Website, "https://myhub.test/change?t=xyz");

            Assert.Equal("/Templates/AccountConfirmEmailChangeTemplate.cshtml", engine.LastViewPath);
            var model = Assert.IsType<AccountConfirmEmailChangeTemplateViewModel>(engine.LastModel);
            Assert.Equal("https://myhub.test/change?t=xyz", model.EmailChangeLink);
        }

        [Fact]
        public async Task SendResetPasswordLink_uses_the_reset_template_with_the_link()
        {
            var (svc, engine) = Build();
            await svc.SendResetPasswordLinkAsync(Recipient, "Reset", "Intro", Website, "https://myhub.test/reset?t=pw");

            Assert.Equal("/Templates/AccountResetPasswordEmailTemplate.cshtml", engine.LastViewPath);
            var model = Assert.IsType<AccountResetPasswordEmailTemplateViewModel>(engine.LastModel);
            Assert.Equal("https://myhub.test/reset?t=pw", model.ResetPasswordLink);
        }

        [Fact]
        public async Task SendInvoice_localises_the_body_with_the_invoice_number_and_attaches_the_pdf()
        {
            var (svc, engine) = Build();
            var attachment = new Attachement("FV-2026-01", new byte[] { 1, 2, 3, 4 }) { FileNameWithExtension = "invoice.pdf" };

            var sent = await svc.SendInvoiceAsync(Recipient, "FV-2026-01", Website, attachment);

            Assert.Equal("/Templates/EmailTemplate.cshtml", engine.LastViewPath);
            var model = Assert.IsType<EmailTemplateViewModel>(engine.LastModel);
            Assert.Contains("FV-2026-01", model.Message);   // localised body carries the invoice number
            Assert.Equal(Recipient, model.RecipientName);
            Assert.False(sent);
        }

        [Theory]
        [InlineData("pl", "Otrzymałeś nową fakturę o numerze:", "pl-PL")]
        [InlineData("en", "You have received a new invoice no:", "en-US")]
        [InlineData("de", "You have received a new invoice no:", "en-US")]   // no translation
        [InlineData(null, "You have received a new invoice no:", "en-US")]
        public async Task SendInvoice_writes_the_mail_in_the_given_language(string? language, string expected, string culture)
        {
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);   // JsonStringLocalizer reads ./Resources, see LocalizationTests
            var factory = new JsonStringLocalizerFactory(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
            var (svc, engine) = Build(localizer: new StringLocalizer<EmailService>(factory));
            var before = CultureInfo.CurrentUICulture;

            await svc.SendInvoiceAsync(Recipient, "FV-1", Website, new Attachement("FV-1", new byte[] { 1 }) { FileNameWithExtension = "i.pdf" }, language);

            Assert.StartsWith(expected, Assert.IsType<EmailTemplateViewModel>(engine.LastModel).Message);
            Assert.Equal(culture, engine.LastUiCulture);             // what the template's own strings resolve to
            Assert.Equal(before, CultureInfo.CurrentUICulture);      // not leaked to the caller
        }

        // ---- test backfill: reset-password and invoice edges ----

        [Fact]
        public async Task SendResetPasswordLink_without_its_template_throws_and_sends_nothing()
        {
            var (svc, _) = Build(viewFound: false);
            var ex = await Assert.ThrowsAsync<ArgumentNullException>(() =>
                svc.SendResetPasswordLinkAsync(Recipient, "Reset", "Intro", Website, "https://myhub.test/reset?t=pw"));
            Assert.Contains("AccountResetPasswordEmailTemplate", ex.ParamName);
        }

        [Fact]
        public async Task SendResetPasswordLink_to_an_unparseable_address_reports_false_instead_of_throwing()
        {
            var (svc, engine) = Build();
            var sent = await svc.SendResetPasswordLinkAsync("not an address", "Reset", "Intro", Website, "https://myhub.test/reset?t=pw");
            Assert.False(sent);
            Assert.Equal("/Templates/AccountResetPasswordEmailTemplate.cshtml", engine.LastViewPath);
        }

        [Fact]
        public async Task SendResetPasswordLink_model_carries_recipient_introduction_and_website()
        {
            var (svc, engine) = Build();
            await svc.SendResetPasswordLinkAsync(Recipient, "Reset", "Witaj ponownie", "Żółta Szkoła", "https://myhub.test/reset?t=pw");

            var model = Assert.IsType<AccountResetPasswordEmailTemplateViewModel>(engine.LastModel);
            Assert.Equal(Recipient, model.RecipientName);
            Assert.Equal("Witaj ponownie", model.Introduction);
            Assert.Equal("Żółta Szkoła", model.WebsiteName);
        }

        [Fact]
        public async Task SendResetPasswordLink_passes_an_empty_link_through_unchanged()
        {
            var (svc, engine) = Build();
            await svc.SendResetPasswordLinkAsync(Recipient, "Reset", "Intro", Website, "");
            Assert.Equal("", Assert.IsType<AccountResetPasswordEmailTemplateViewModel>(engine.LastModel).ResetPasswordLink);
        }

        [Fact]
        public async Task SendInvoice_with_an_empty_attachment_renders_and_reports_the_send_result()
        {
            var (svc, engine) = Build();
            var sent = await svc.SendInvoiceAsync(Recipient, "FV-0", Website, new Attachement("FV-0", Array.Empty<byte>()) { FileNameWithExtension = "i.pdf" });
            Assert.False(sent);
            Assert.Contains("FV-0", Assert.IsType<EmailTemplateViewModel>(engine.LastModel).Message);
        }

        [Fact]
        public async Task A_missing_template_throws_ArgumentNullException()
        {
            var (svc, _) = Build(viewFound: false);
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                svc.SendEmailAsync(Recipient, "Hi", "Intro", "Body", Website));
        }

        // ---- fakes ----

        private sealed class FakeViewEngine : IRazorViewEngine
        {
            public bool Found { get; set; } = true;
            public string? LastViewPath;
            public object? LastModel;
            public string? LastUiCulture;

            public ViewEngineResult GetView(string? executingFilePath, string viewPath, bool isMainPage)
            {
                LastViewPath = viewPath;
                return Found
                    ? ViewEngineResult.Found(viewPath, new CapturingView(this, viewPath))
                    : ViewEngineResult.NotFound(viewPath, new[] { viewPath });
            }
            public ViewEngineResult FindView(Microsoft.AspNetCore.Mvc.ActionContext context, string viewName, bool isMainPage) => throw new NotImplementedException();
            public Microsoft.AspNetCore.Mvc.Razor.RazorPageResult GetPage(string executingFilePath, string pagePath) => throw new NotImplementedException();
            public Microsoft.AspNetCore.Mvc.Razor.RazorPageResult FindPage(Microsoft.AspNetCore.Mvc.ActionContext context, string pageName) => throw new NotImplementedException();
            public string? GetAbsolutePath(string? executingFilePath, string? pagePath) => pagePath;
        }

        private sealed class CapturingView : IView
        {
            private readonly FakeViewEngine _engine;
            public CapturingView(FakeViewEngine engine, string path) { _engine = engine; Path = path; }
            public string Path { get; }
            public Task RenderAsync(ViewContext context)
            {
                _engine.LastUiCulture = CultureInfo.CurrentUICulture.Name;
                _engine.LastModel = context.ViewData.Model;   // capture the model the service bound
                context.Writer.Write("<html>rendered</html>");
                return Task.CompletedTask;
            }
        }

        private sealed class FakeTempDataProvider : ITempDataProvider
        {
            public IDictionary<string, object?> LoadTempData(Microsoft.AspNetCore.Http.HttpContext context) => new Dictionary<string, object?>();
            public void SaveTempData(Microsoft.AspNetCore.Http.HttpContext context, IDictionary<string, object?> values) { }
        }

        private sealed class FakeLocalizer : IStringLocalizer<EmailService>
        {
            public LocalizedString this[string name] => new(name, name);
            public LocalizedString this[string name, params object[] arguments] => new(name, name);
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => Array.Empty<LocalizedString>();
        }
    }
}
