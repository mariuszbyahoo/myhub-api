using System;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-181: GetExternalLoginInfoAsync(expectedXsrf) dropped expectedXsrf instead of passing it to the
    // framework SignInManager, so the external-login XSRF check (the "link a login to THIS user" binding
    // used by Manage/ExternalLogins) never ran. These run the real SignInManager against an external
    // cookie built by ConfigureExternalAuthenticationProperties, so the XsrfId item is the framework's own.
    public class MyHubSignInManagerExternalLoginTests
    {
        private const string Provider = "TestProvider";
        private const string ProviderKey = "external-subject-123";
        private const string UserId = "aaaaaaaa-0000-0000-0000-000000000001";

        private static MyHubSignInManager NewSut(string? xsrfInExternalCookie)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
            services.AddIdentity<MyHubUser, IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
            services.AddSingleton<IAuthenticationService>(new ExternalCookieAuthenticationService(xsrfInExternalCookie));
            var accessor = new HttpContextAccessor();
            services.AddSingleton<IHttpContextAccessor>(accessor);

            var provider = services.BuildServiceProvider();
            accessor.HttpContext = new DefaultHttpContext { RequestServices = provider };

            return new MyHubSignInManager(
                provider.GetRequiredService<SignInManager<MyHubUser>>(),
                provider.GetRequiredService<UserManager<MyHubUser>>());
        }

        [Fact]
        public async Task Mismatching_xsrf_rejects_the_external_login()
        {
            var sut = NewSut(xsrfInExternalCookie: UserId);

            Assert.Null(await sut.GetExternalLoginInfoAsync("bbbbbbbb-0000-0000-0000-000000000002"));
        }

        [Fact]
        public async Task Expected_xsrf_missing_from_the_external_cookie_rejects_the_external_login()
        {
            var sut = NewSut(xsrfInExternalCookie: null);

            Assert.Null(await sut.GetExternalLoginInfoAsync(UserId));
        }

        [Fact]
        public async Task Matching_xsrf_returns_the_external_login()
        {
            var sut = NewSut(xsrfInExternalCookie: UserId);

            var info = await sut.GetExternalLoginInfoAsync(UserId);

            Assert.NotNull(info);
            Assert.Equal(Provider, info!.LoginProvider);
            Assert.Equal(ProviderKey, info.ProviderKey);
        }

        [Fact]
        public async Task No_expected_xsrf_keeps_the_plain_external_login_flow_working()
        {
            var sut = NewSut(xsrfInExternalCookie: null);

            Assert.NotNull(await sut.GetExternalLoginInfoAsync());
        }

        [Fact]
        public async Task No_expected_xsrf_accepts_an_external_cookie_that_carries_one()
        {
            var info = await NewSut(xsrfInExternalCookie: UserId).GetExternalLoginInfoAsync(null);

            Assert.Equal(ProviderKey, info!.ProviderKey);
        }

        // ---- test backfill: ConfigureExternalAuthenticationProperties (no rejection path) ----

        [Fact]
        public void ConfigureExternalAuthenticationProperties_carries_the_provider_and_the_redirect()
        {
            var properties = NewSut(null).ConfigureExternalAuthenticationProperties(Provider, "/account/external-callback");

            Assert.Equal("/account/external-callback", properties.RedirectUri);
            Assert.Equal(Provider, properties.Items["LoginProvider"]);
        }

        [Fact]
        public void ConfigureExternalAuthenticationProperties_with_a_user_id_binds_the_login_to_that_user()
            => Assert.Equal(UserId, NewSut(null).ConfigureExternalAuthenticationProperties(Provider, "/cb", UserId).Items["XsrfId"]);

        [Fact]
        public void ConfigureExternalAuthenticationProperties_without_a_user_id_has_no_xsrf_binding()
            => Assert.False(NewSut(null).ConfigureExternalAuthenticationProperties(Provider, "/cb").Items.ContainsKey("XsrfId"));

        [Fact]
        public void ConfigureExternalAuthenticationProperties_with_null_provider_and_redirect_keeps_both_null()
        {
            var properties = NewSut(null).ConfigureExternalAuthenticationProperties(null, null);

            Assert.Null(properties.RedirectUri);
            Assert.Null(properties.Items["LoginProvider"]);
        }

        // Stands in for the external (Identity.External) cookie: authenticating it yields the principal the
        // provider returned plus the properties SignInManager itself wrote when the challenge started.
        private sealed class ExternalCookieAuthenticationService : IAuthenticationService
        {
            private readonly string? _xsrf;

            public ExternalCookieAuthenticationService(string? xsrf) => _xsrf = xsrf;

            public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
            {
                if (scheme != IdentityConstants.ExternalScheme) return Task.FromResult(AuthenticateResult.NoResult());

                var signInManager = context.RequestServices.GetRequiredService<SignInManager<MyHubUser>>();
                var properties = signInManager.ConfigureExternalAuthenticationProperties(Provider, "/callback", _xsrf);
                var principal = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, ProviderKey) }, Provider));

                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, properties, scheme)));
            }

            public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
            public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
            public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => Task.CompletedTask;
            public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        }
    }
}
