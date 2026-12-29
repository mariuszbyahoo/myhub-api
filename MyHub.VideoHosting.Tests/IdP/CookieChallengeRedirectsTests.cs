using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // RR-API-22 (KAN-232), design §2.4 "Cookie challenge": the Identity application cookie's challenge/forbid.
    // Browser navigation (Accept: text/html) -> SPA /login and /error?status=403. fetch/XHR -> raw 401/403. Wired exactly as Program.cs does
    // (ConfigureApplicationCookie + CookieChallengeRedirects.Apply).
    public class CookieChallengeRedirectsTests
    {
        private const string ApiUrl = "https://api.acme.example.com";
        private const string SpaBase = "https://acme.example.com";
        private const string Html = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

        [Fact]
        public async Task Html_navigation_to_a_protected_endpoint_redirects_to_the_spa_login_landing()
        {
            using var host = new Host();

            var res = await host.Get("/protected", Html);

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal(SpaBase + "/login", res.Headers.Location!.ToString());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("*/*")]
        [InlineData("application/json")]
        public async Task Xhr_to_a_protected_endpoint_gets_a_raw_401(string? accept)
        {
            using var host = new Host();

            var res = await host.Get("/protected", accept);

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Null(res.Headers.Location);
        }

        [Fact]
        public async Task Html_navigation_forbidden_redirects_to_the_spa_error_screen()
        {
            using var host = new Host();

            var res = await host.Get("/forbidden", Html);

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Equal(SpaBase + "/error?status=403", res.Headers.Location!.ToString());
        }

        [Fact]
        public async Task Xhr_forbidden_gets_a_raw_403()
        {
            using var host = new Host();

            var res = await host.Get("/forbidden", "application/json");

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Null(res.Headers.Location);
        }

        // ---------------- direct tests: Apply and WantsHtml (test backfill) ----------------

        private static AuthOptions Options(string spaBase = SpaBase) => new() { SpaBaseUrl = spaBase };

        private static async Task<HttpContext> RaiseAsync(CookieAuthenticationOptions options, bool login, string? accept)
        {
            var ctx = new DefaultHttpContext();
            if (accept != null) ctx.Request.Headers.Accept = accept;
            var scheme = new AuthenticationScheme(IdentityConstants.ApplicationScheme, null, typeof(CookieAuthenticationHandler));
            var redirect = new RedirectContext<CookieAuthenticationOptions>(ctx, scheme, options, new AuthenticationProperties(), "/ignored");
            if (login) await options.Events.OnRedirectToLogin(redirect);
            else await options.Events.OnRedirectToAccessDenied(redirect);
            return ctx;
        }

        [Fact]
        public async Task Apply_wires_a_login_challenge_that_sends_a_browser_to_the_login_landing()
        {
            var options = new CookieAuthenticationOptions();
            var authOptions = Options();

            CookieChallengeRedirects.Apply(options, authOptions, new AccountLinkBuilder(authOptions));

            var ctx = await RaiseAsync(options, login: true, Html);
            Assert.Equal(StatusCodes.Status302Found, ctx.Response.StatusCode);
            Assert.Equal(SpaBase + "/login", ctx.Response.Headers.Location.ToString());
        }

        [Fact]
        public void Apply_refuses_null_links()
        {
            var ex = Assert.Throws<ArgumentNullException>(() => CookieChallengeRedirects.Apply(new CookieAuthenticationOptions(), Options(), null!));
            Assert.Equal("links", ex.ParamName);
        }

        [Fact]
        public async Task Apply_with_a_trailing_slash_on_the_spa_base_builds_one_slash_before_error()
        {
            var options = new CookieAuthenticationOptions();
            var authOptions = Options(SpaBase + "//");

            CookieChallengeRedirects.Apply(options, authOptions, new AccountLinkBuilder(authOptions));

            var ctx = await RaiseAsync(options, login: false, Html);
            Assert.Equal(SpaBase + "/error?status=403", ctx.Response.Headers.Location.ToString());
        }

        [Fact]
        public async Task Apply_answers_a_request_without_accept_with_a_raw_status_and_no_location()
        {
            var options = new CookieAuthenticationOptions();
            CookieChallengeRedirects.Apply(options, Options(), new AccountLinkBuilder(Options()));

            var login = await RaiseAsync(options, login: true, accept: null);
            var denied = await RaiseAsync(options, login: false, accept: null);

            Assert.Equal(StatusCodes.Status401Unauthorized, login.Response.StatusCode);
            Assert.Equal(StatusCodes.Status403Forbidden, denied.Response.StatusCode);
            Assert.Empty(login.Response.Headers.Location.ToString());
            Assert.Empty(denied.Response.Headers.Location.ToString());
        }

        private static HttpRequest RequestWith(params string[] accept)
        {
            var ctx = new DefaultHttpContext();
            if (accept.Length > 0) ctx.Request.Headers.Accept = accept;
            return ctx.Request;
        }

        [Fact]
        public void WantsHtml_is_true_for_a_browser_navigation() => Assert.True(CookieChallengeRedirects.WantsHtml(RequestWith(Html)));

        [Theory]
        [InlineData("application/json")]
        [InlineData("*/*")]
        [InlineData("application/xhtml+xml")]
        public void WantsHtml_is_false_for_fetch_and_api_accept_values(string accept)
            => Assert.False(CookieChallengeRedirects.WantsHtml(RequestWith(accept)));

        [Fact]
        public void WantsHtml_is_false_without_an_accept_header() => Assert.False(CookieChallengeRedirects.WantsHtml(RequestWith()));

        [Fact]
        public void WantsHtml_matches_text_html_case_insensitively() => Assert.True(CookieChallengeRedirects.WantsHtml(RequestWith("TEXT/HTML")));

        [Fact]
        public void WantsHtml_finds_text_html_in_a_second_accept_header_value()
            => Assert.True(CookieChallengeRedirects.WantsHtml(RequestWith("application/json", "text/html")));

        private sealed class Host : IDisposable
        {
            private readonly TestServer _server;
            private readonly HttpClient _client;

            public Host()
            {
                var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ApiUrl"] = ApiUrl,
                    ["ClientUrl"] = SpaBase,
                    ["Auth:RegistrableDomain"] = "acme.example.com",
                }).Build();
                var authOptions = AuthOptions.Read(config, isDevelopment: false);
                var links = new AccountLinkBuilder(authOptions);

                var builder = new WebHostBuilder()
                    .ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
                        services.AddAuthorization();
                        services.ConfigureApplicationCookie(o => CookieChallengeRedirects.Apply(o, authOptions, links));
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseAuthentication();
                        app.UseAuthorization();
                        app.UseEndpoints(e =>
                        {
                            e.MapGet("/protected", () => "secret").RequireAuthorization();
                            e.MapGet("/forbidden", (HttpContext ctx) => ctx.ForbidAsync(IdentityConstants.ApplicationScheme));
                        });
                    });
                _server = new TestServer(builder);
                _client = _server.CreateClient();
            }

            public Task<HttpResponseMessage> Get(string route, string? accept)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, route);
                if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
                return _client.SendAsync(request);
            }

            public void Dispose()
            {
                _client.Dispose();
                _server.Dispose();
            }
        }
    }
}
