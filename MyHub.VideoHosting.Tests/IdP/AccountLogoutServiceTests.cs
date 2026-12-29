using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-235 (design §2.4): the one logout. Signs out the Identity cookies, revokes the presented ltrt's family,
    // deletes ltrt and stac with the attributes they were issued with.
    public class AccountLogoutServiceTests
    {
        private readonly Recorder<IMyHubSignInManager> _signIn = Recorder<IMyHubSignInManager>.Create();
        private readonly Recorder<IRefreshTokenService> _refresh = Recorder<IRefreshTokenService>.Create();

        private AccountLogoutService Service() => new(_signIn.Proxy, _refresh.Proxy, NullLogger<AccountLogoutService>.Instance);

        private static DefaultHttpContext Request(string? cookieHeader)
        {
            var ctx = new DefaultHttpContext();
            if (cookieHeader != null) ctx.Request.Headers.Cookie = cookieHeader;
            return ctx;
        }

        private static string[] SetCookies(HttpContext ctx) => ctx.Response.Headers.SetCookie.Select(v => v!).ToArray();

        private string[] RevokedTokens() => _refresh.Calls
            .Where(c => c.Method.Name == nameof(IRefreshTokenService.RevokeRefreshTokenFamily))
            .Select(c => (string)c.Args[0]!).ToArray();

        private bool SignedOut() => _signIn.Calls.Any(c => c.Method.Name == nameof(IMyHubSignInManager.SignOutAsync));

        [Fact]
        public async Task LogoutAsync_signs_out_revokes_the_presented_family_and_deletes_both_token_cookies()
        {
            var ctx = Request("ltrt=refresh-1; stac=access-1");

            await Service().LogoutAsync(ctx);

            Assert.True(SignedOut());
            Assert.Equal(new[] { "refresh-1" }, RevokedTokens());
            var cookies = SetCookies(ctx);
            Assert.Contains(cookies, c => c.StartsWith("ltrt=;"));
            Assert.Contains(cookies, c => c.StartsWith("stac=;"));
        }

        [Fact]
        public async Task LogoutAsync_without_token_cookies_revokes_nothing_and_deletes_nothing()
        {
            var ctx = Request(null);

            await Service().LogoutAsync(ctx);

            Assert.True(SignedOut());
            Assert.Empty(RevokedTokens());
            Assert.Empty(SetCookies(ctx));
        }

        [Fact]
        public async Task LogoutAsync_with_an_empty_ltrt_deletes_the_cookie_without_revoking()
        {
            // The header parser drops an empty cookie, so the collection is set directly.
            var ctx = new DefaultHttpContext();
            ctx.Features.Set<IRequestCookiesFeature>(new RequestCookiesFeature(new Cookies(("ltrt", ""))));

            await Service().LogoutAsync(ctx);

            Assert.Empty(RevokedTokens());
            var cookies = SetCookies(ctx);
            Assert.Single(cookies);
            Assert.StartsWith("ltrt=;", cookies[0]);
        }

        [Fact]
        public async Task LogoutAsync_with_only_stac_deletes_stac_and_leaves_ltrt_alone()
        {
            var ctx = Request("stac=access-1");

            await Service().LogoutAsync(ctx);

            Assert.Empty(RevokedTokens());
            var cookies = SetCookies(ctx);
            Assert.Single(cookies);
            Assert.StartsWith("stac=;", cookies[0]);
        }

        [Fact]
        public async Task LogoutAsync_deletes_with_the_issuing_attributes_secure_httponly_lax_and_an_expiry_in_the_past()
        {
            var ctx = Request("ltrt=refresh-1; stac=access-1");

            await Service().LogoutAsync(ctx);

            foreach (var cookie in SetCookies(ctx))
            {
                var lower = cookie.ToLowerInvariant();
                Assert.Contains("secure", lower);
                Assert.Contains("httponly", lower);
                Assert.Contains("samesite=lax", lower);
                Assert.Contains("expires=thu, 01 jan 1970", lower);
                Assert.DoesNotContain("domain=", lower);
            }
        }

        [Fact]
        public async Task LogoutAsync_keeps_the_remember_browser_cookie_and_other_cookies()
        {
            var ctx = Request("ltrt=refresh-1; Identity.TwoFactorRememberMe=keep; other=keep");

            await Service().LogoutAsync(ctx);

            Assert.DoesNotContain(SetCookies(ctx), c => c.StartsWith("Identity.TwoFactorRememberMe") || c.StartsWith("other="));
        }

        private sealed class Cookies : IRequestCookieCollection
        {
            private readonly Dictionary<string, string> _values;
            public Cookies(params (string Name, string Value)[] values) => _values = values.ToDictionary(v => v.Name, v => v.Value);
            public string? this[string key] => _values.TryGetValue(key, out var v) ? v : null;
            public int Count => _values.Count;
            public ICollection<string> Keys => _values.Keys;
            public bool ContainsKey(string key) => _values.ContainsKey(key);
            public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value) => _values.TryGetValue(key, out value);
            public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _values.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
