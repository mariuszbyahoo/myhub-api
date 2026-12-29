using System.Net;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.DTOs.Email;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>The invoice mail as the shipped template and resources render it, in both languages.</summary>
    [Collection("app")]
    public class InvoiceMailLanguageTests
    {
        private readonly AppFixture _app;
        public InvoiceMailLanguageTests(AppFixture app) => _app = app;

        [Theory]
        [InlineData("pl", "Witaj", "Otrzymałeś nową fakturę o numerze:  FV-1", "Z ciepłym pozdrowieniem")]
        [InlineData("en", "Hello", "You have received a new invoice no:  FV-1", "Best regards")]
        public async Task The_whole_mail_is_in_the_given_language(string language, string greeting, string message, string closing)
        {
            using var scope = _app.NewScope();
            var views = new RecordingViewEngine(scope.ServiceProvider.GetRequiredService<IRazorViewEngine>());
            // Nothing listens on that port: the send fails after the mail is rendered.
            var mails = new EmailService(NullLogger<EmailService>.Instance, "127.0.0.1", 65001, "sender@test.local", "pw", views,
                scope.ServiceProvider.GetRequiredService<ITempDataProvider>(), scope.ServiceProvider);

            await mails.SendInvoiceAsync("buyer@test.local", "FV-1", "MyHub",
                new Attachement("FV-1", new byte[] { 1 }) { FileNameWithExtension = "FV-1.pdf" }, language);

            var html = WebUtility.HtmlDecode(views.Html);
            Assert.Contains(greeting, html);
            Assert.Contains(message, html);
            Assert.Contains(closing, html);
        }

        private sealed class RecordingViewEngine(IRazorViewEngine inner) : IRazorViewEngine
        {
            public string Html { get; private set; } = string.Empty;

            public ViewEngineResult GetView(string? executingFilePath, string viewPath, bool isMainPage)
            {
                var result = inner.GetView(executingFilePath, viewPath, isMainPage);
                return result.Success ? ViewEngineResult.Found(viewPath, new RecordingView(result.View, this)) : result;
            }

            public ViewEngineResult FindView(ActionContext context, string viewName, bool isMainPage) => inner.FindView(context, viewName, isMainPage);
            public RazorPageResult GetPage(string executingFilePath, string pagePath) => inner.GetPage(executingFilePath, pagePath);
            public RazorPageResult FindPage(ActionContext context, string pageName) => inner.FindPage(context, pageName);
            public string? GetAbsolutePath(string? executingFilePath, string? pagePath) => inner.GetAbsolutePath(executingFilePath, pagePath);

            private sealed class RecordingView(IView view, RecordingViewEngine owner) : IView
            {
                public string Path => view.Path;
                public async Task RenderAsync(ViewContext context)
                {
                    await view.RenderAsync(context);
                    owner.Html = context.Writer.ToString()!;
                }
            }
        }
    }
}
