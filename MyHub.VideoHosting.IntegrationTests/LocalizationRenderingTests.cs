using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.API.Templates;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// i18n through the REAL app. The request culture: UseRequestLocalization is applied, English is the default, the
    /// pl-PL culture cookie selects Polish (root cause #2 lock), and without a cookie Accept-Language decides. The email templates: the real view engine finds and
    /// renders every one of them, localized, without runtime compilation (KAN-250) — EmailServiceTests fakes the engine.
    /// </summary>
    [Collection("app")]
    public class LocalizationRenderingTests
    {
        private readonly AppFixture _app;
        public LocalizationRenderingTests(AppFixture app) => _app = app;

        [Theory]
        [InlineData(null, null, "en-US")]
        [InlineData("pl-PL", null, "pl-PL")]
        [InlineData(null, "pl-PL", "pl-PL")]
        [InlineData(null, "pl", "pl-PL")]
        [InlineData(null, "de-DE,pl;q=0.5,en;q=0.9", "en-US")]
        [InlineData(null, "pl;q=0,de", "en-US")]
        [InlineData("en-US", "pl-PL", "en-US")]
        public async Task Mail_subject_follows_the_culture_cookie_then_accept_language_then_english(
            string? cookieCulture, string? acceptLanguage, string expectedCulture)
        {
            var email = $"i18n-{Guid.NewGuid():N}@test.local";
            using (var scope = _app.NewScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                Assert.True((await users.CreateAsync(new MyHubUser { UserName = email, Email = email, EmailConfirmed = true }, "I18n!Test-2026")).Succeeded);
            }

            using var client = _app.CreatePasswordResetApiClient();
            var req = new HttpRequestMessage(HttpMethod.Post, "/account/forgot-password")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { email }), Encoding.UTF8, "application/json"),
            };
            if (cookieCulture != null)
                req.Headers.Add("Cookie", $"{CookieRequestCultureProvider.DefaultCookieName}=" +
                    CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(cookieCulture)));
            if (acceptLanguage != null) req.Headers.TryAddWithoutValidation("Accept-Language", acceptLanguage);
            var res = await client.SendAsync(AccountApiCsrf.AddSpaHeaders(req));
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);

            Assert.NotEqual(Resource("en-US", "ForgotPasswordEmailSubject"), Resource("pl-PL", "ForgotPasswordEmailSubject"));
            Assert.Equal(Resource(expectedCulture, "ForgotPasswordEmailSubject"), Assert.Single(_app.PasswordResetMail.To(email)).Subject);
        }

        public static IEnumerable<object[]> Templates()
        {
            const string link = "https://spa.myhub.local/account/x?userId=1&code=abc";
            var models = new (string Name, object Model, bool HasLink)[]
            {
                ("EmailTemplate", new EmailTemplateViewModel("reader@test.local", "The message", "The introduction", "MyHub"), false),
                ("AccountActivationEmailTemplate", new AccountActivationEmailTemplateViewModel("reader@test.local", "The introduction", "https://myhub.test", "MyHub", link), true),
                ("AccountConfirmEmailChangeTemplate", new AccountConfirmEmailChangeTemplateViewModel("reader@test.local", "The message", "The introduction", "MyHub", link), true),
                ("AccountResetPasswordEmailTemplate", new AccountResetPasswordEmailTemplateViewModel("reader@test.local", "The introduction", "MyHub", link), true),
            };
            foreach (var (name, model, hasLink) in models)
                foreach (var culture in new[] { "en-US", "pl-PL" })
                    yield return new object[] { name, model, hasLink ? link : null!, culture };
        }

        [Theory]
        [MemberData(nameof(Templates))]
        public async Task Every_email_template_renders_localized(string template, object model, string? link, string culture)
        {
            var html = WebUtility.HtmlDecode(await RenderAsync(template, model, culture));

            Assert.Contains($"{Resource(culture, "Hello")}, reader@test.local", html);
            Assert.Contains(Resource(culture, "BestRegards"), html);
            if (link != null) Assert.Contains($"href='{link}'", html);
        }

        // Runs EmailService's own (private) rendering with the app's view engine: the HTML is otherwise only visible on
        // the SMTP wire.
        private async Task<string> RenderAsync(string template, object model, string culture)
        {
            using var scope = _app.NewScope();
            var service = Assert.IsType<EmailService>(scope.ServiceProvider.GetRequiredService<IEmailService>());
            var render = typeof(EmailService).GetMethod("RenderViewToStringAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(model.GetType());

            var previous = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            try { return await (Task<string>)render.Invoke(service, new[] { template, model })!; }
            finally { CultureInfo.CurrentUICulture = previous; }
        }

        private static string Resource(string culture, string key) =>
            JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Resources", culture + ".json")))
                .RootElement.GetProperty(key).GetString()!;
    }
}
