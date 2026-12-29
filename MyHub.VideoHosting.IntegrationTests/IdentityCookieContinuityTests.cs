using System.Net;
using System.Text.Json;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-250: replacing AddDefaultIdentity (Identity.UI) with AddIdentity must not sign anyone out. A small host with
    /// the registration as it was BEFORE the change issues a session cookie, using the app's key ring and database, and
    /// the real app must accept it. This is the only reason the test project references Identity.UI.
    /// </summary>
    [Collection("app")]
    public class IdentityCookieContinuityTests
    {
        private readonly AppFixture _app;
        public IdentityCookieContinuityTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Session_cookie_issued_by_the_previous_registration_still_authenticates()
        {
            var email = $"continuity-{Guid.NewGuid():N}@test.local";
            string userId;
            using (var scope = _app.NewScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = true };
                Assert.True((await users.CreateAsync(user, "Continuity!Test-2026")).Succeeded);
                userId = user.Id.ToString();
            }

            var cookie = await IssueWithPreviousRegistrationAsync(userId);
            Assert.StartsWith(".AspNetCore.Identity.Application=", cookie);

            Assert.True((await SessionAsync(cookie)).GetProperty("authenticated").GetBoolean());
            // Control: the assertion above depends on the ticket, not on the mere presence of a cookie.
            Assert.False((await SessionAsync(".AspNetCore.Identity.Application=not-a-ticket")).GetProperty("authenticated").GetBoolean());
        }

        [Fact]
        public async Task Schemes_and_cookie_names_are_unchanged()
        {
            var schemes = _app.Services.GetRequiredService<IAuthenticationSchemeProvider>();
            var cookies = _app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
            foreach (var scheme in new[]
            {
                "Identity.Application", "Identity.External", "Identity.TwoFactorRememberMe", "Identity.TwoFactorUserId",
            })
            {
                Assert.NotNull(await schemes.GetSchemeAsync(scheme));
                Assert.Equal(scheme == "Identity.Application" ? ".AspNetCore.Identity.Application" : scheme, cookies.Get(scheme).Cookie.Name);
            }
            Assert.Null(await schemes.GetSchemeAsync(CookieAuthenticationDefaults.AuthenticationScheme));
        }

        private async Task<string> IssueWithPreviousRegistrationAsync(string userId)
        {
            string connection;
            using (var scope = _app.NewScope())
                connection = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString()!;

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration["AllowedHosts"] = "*";   // it finds the app's appsettings.json next to the test assembly
            builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connection));
            // DALExtensions as of e409df2.
            builder.Services.AddDefaultIdentity<MyHubUser>(options =>
            {
                options.SignIn.RequireConfirmedAccount = true;
                options.Tokens.AuthenticatorTokenProvider = TokenOptions.DefaultAuthenticatorProvider;
            })
                .AddRoles<IdentityRole>()
                .AddEntityFrameworkStores<AppDbContext>();
            builder.Services.AddSingleton(_app.Services.GetRequiredService<IDataProtectionProvider>());

            await using var previous = builder.Build();
            previous.MapGet("/sign-in", async (UserManager<MyHubUser> users, SignInManager<MyHubUser> signIn) =>
                await signIn.SignInAsync((await users.FindByIdAsync(userId))!, isPersistent: false));
            await previous.StartAsync();

            using var client = previous.GetTestServer().CreateClient();
            client.BaseAddress = new Uri(AppFixture.ApiUrl);
            var res = await client.GetAsync("/sign-in");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return Assert.Single(res.Headers.GetValues("Set-Cookie"), c => c.StartsWith(".AspNetCore.Identity.Application=")).Split(';')[0];
        }

        private async Task<JsonElement> SessionAsync(string cookie)
        {
            using var client = _app.Server.CreateClient();
            client.BaseAddress = new Uri(AppFixture.ApiUrl);
            var req = new HttpRequestMessage(HttpMethod.Get, "/account/session");
            req.Headers.Add("Cookie", cookie);
            var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
        }
    }
}
