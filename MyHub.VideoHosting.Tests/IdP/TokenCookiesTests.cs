using MyHub.VideoHosting.API.Auth;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // The attributes of the stac/ltrt cookies, shared by every place that issues or deletes them.
    public class TokenCookiesTests
    {
        [Fact]
        public void Options_are_HttpOnly_Secure_and_SameSite_Lax()
        {
            var options = TokenCookies.Options();

            Assert.True(options.HttpOnly);
            Assert.True(options.Secure);
            Assert.Equal(SameSiteMode.Lax, options.SameSite);
        }

        [Fact]
        public void Options_never_carry_a_domain_so_the_cookies_stay_host_only()
            => Assert.Null(TokenCookies.Options().Domain);

        [Fact]
        public void Options_are_a_new_instance_per_call_so_one_caller_cannot_change_another()
        {
            var first = TokenCookies.Options();
            first.Secure = false;
            first.Domain = "evil.test";

            var second = TokenCookies.Options();

            Assert.NotSame(first, second);
            Assert.True(second.Secure);
            Assert.Null(second.Domain);
        }

        [Fact]
        public void Options_leave_lifetime_to_the_caller_and_use_the_root_path()
        {
            var options = TokenCookies.Options();

            Assert.Null(options.Expires);
            Assert.Null(options.MaxAge);
            Assert.Equal("/", options.Path);
        }

        [Fact]
        public void Options_used_for_a_delete_give_a_secure_httponly_lax_cookie_without_a_domain()
        {
            var context = new DefaultHttpContext();

            context.Response.Cookies.Delete("ltrt", TokenCookies.Options());

            var header = context.Response.Headers.SetCookie.ToString().ToLowerInvariant();
            Assert.StartsWith("ltrt=;", header);
            Assert.Contains("secure", header);
            Assert.Contains("httponly", header);
            Assert.Contains("samesite=lax", header);
            Assert.DoesNotContain("domain=", header);
        }
    }
}
