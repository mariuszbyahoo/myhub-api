using System;
using System.Collections.Generic;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // RR-API-10 (KAN-226): IAccountLinkBuilder returns the SPA routes (design §1.3, §2.6, §2.8). No link carries returnUrl.
    public class AccountLinkBuilderTests
    {
        internal static AccountLinkBuilder Builder(string? spaLoginPath = null)
        {
            var values = new Dictionary<string, string?>
            {
                ["ApiUrl"] = "https://api.acme.example.com/",
                ["ClientUrl"] = "https://acme.example.com/",
                ["Auth:RegistrableDomain"] = "acme.example.com",
                ["Auth:SpaLoginPath"] = spaLoginPath,
            };
            return new AccountLinkBuilder(AuthOptions.Read(
                new ConfigurationBuilder().AddInMemoryCollection(values).Build(), isDevelopment: false));
        }

        public static IEnumerable<object[]> AllLinks()
        {
            var b = Builder();
            yield return new object[] { b.ConfirmEmail("u1", "c0de") };
            yield return new object[] { b.ResetPassword("c0de") };
            yield return new object[] { b.ConfirmEmailChange("u1", "new@example.com", "c0de") };
            yield return new object[] { b.Register() };
            yield return new object[] { b.Manage() };
            yield return new object[] { b.Login() };
            yield return new object[] { b.LoginLanding() };
            yield return new object[] { b.Logout() };
            yield return new object[] { b.StripeOnboardingRefresh() };
        }

        [Fact]
        public void Links_are_spa_routes_on_the_spa_base_url()
        {
            var b = Builder();

            Assert.Equal("https://acme.example.com/account/confirm-email?userId=u1&code=c0de", b.ConfirmEmail("u1", "c0de"));
            Assert.Equal("https://acme.example.com/account/reset-password?code=c0de", b.ResetPassword("c0de"));
            Assert.Equal("https://acme.example.com/account/confirm-email-change?userId=u1&email=new%40example.com&code=c0de",
                b.ConfirmEmailChange("u1", "new@example.com", "c0de"));
            Assert.Equal("https://acme.example.com/account/register", b.Register());
            Assert.Equal("https://acme.example.com/account/manage", b.Manage());
            Assert.Equal("https://acme.example.com/account/login", b.Login());
            Assert.Equal("https://acme.example.com/login", b.LoginLanding());
            Assert.Equal("https://acme.example.com/logout", b.Logout());
        }

        [Fact]
        public void Stripe_refresh_url_is_the_spa_refresh_route()
        {
            var b = Builder();
            Assert.Equal("https://acme.example.com/admin/payments/onboarding-refresh", b.StripeOnboardingRefresh());
            Assert.Equal(b.StripeOnboardingRefresh(), ((IStripeOnboardingLinkTargets)b).RefreshUrl);
        }

        [Fact]
        public void Login_follows_the_configured_spa_login_path()
            => Assert.Equal("https://acme.example.com/signin", Builder("/signin").Login());

        [Fact]
        public void Login_landing_is_the_pkce_landing_regardless_of_the_spa_login_path()
            => Assert.Equal("https://acme.example.com/login", Builder("/signin").LoginLanding());

        [Fact]
        public void Query_values_are_escaped()
        {
            var link = Builder().ConfirmEmailChange("a&b=c", "x+y@example.com", "ab/cd?ef");
            Assert.EndsWith("?userId=a%26b%3Dc&email=x%2By%40example.com&code=ab%2Fcd%3Fef", link);
        }

        [Theory]
        [MemberData(nameof(AllLinks))]
        public void No_link_carries_a_return_url_or_points_at_identity(string link)
        {
            Assert.DoesNotContain("returnurl", link.ToLowerInvariant());
            Assert.DoesNotContain("/identity/", link.ToLowerInvariant());
        }
            // ---------------- direct tests per link (test backfill) ----------------

        private static AccountLinkBuilder Raw(string spaBaseUrl, string spaLoginPath = AuthOptions.DefaultSpaLoginPath)
            => new(new AuthOptions { SpaBaseUrl = spaBaseUrl, SpaLoginPath = spaLoginPath });

        private static void AssertSpaLink(string link)
        {
            Assert.StartsWith("https://acme.example.com/", link);
            Assert.DoesNotContain("api.acme.example.com", link);
            Assert.DoesNotContain("/identity/", link, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Ctor_trims_trailing_slashes_of_the_spa_base()
            => Assert.Equal("https://acme.example.com/account/register", Raw("https://acme.example.com///").Register());

        [Fact]
        public void Ctor_refuses_null_options() => Assert.Throws<ArgumentNullException>(() => new AccountLinkBuilder(null!));

        [Fact]
        public void Ctor_keeps_a_path_prefix_of_the_spa_base()
            => Assert.Equal("https://acme.example.com/app/account/manage", Raw("https://acme.example.com/app/").Manage());

        [Fact]
        public void Ctor_with_an_empty_base_builds_root_relative_links()
            => Assert.Equal("/account/register", Raw("").Register());

        [Fact]
        public void ConfirmEmail_refuses_a_null_code()
            => Assert.Equal("code", Assert.Throws<ArgumentNullException>(() => Builder().ConfirmEmail("u1", null!)).ParamName);

        [Fact]
        public void ConfirmEmail_with_empty_values_keeps_both_parameters()
            => Assert.Equal("https://acme.example.com/account/confirm-email?userId=&code=", Builder().ConfirmEmail("", ""));

        [Fact]
        public void ConfirmEmail_escapes_unicode()
            => Assert.EndsWith("?userId=%C5%BC&code=%F0%9F%8E%AC", Builder().ConfirmEmail("ż", "🎬"));

        [Fact]
        public void ResetPassword_refuses_a_null_code()
            => Assert.Equal("code", Assert.Throws<ArgumentNullException>(() => Builder().ResetPassword(null!)).ParamName);

        [Fact]
        public void ResetPassword_with_an_empty_code_keeps_the_parameter()
            => Assert.Equal("https://acme.example.com/account/reset-password?code=", Builder().ResetPassword(""));

        [Fact]
        public void ResetPassword_keeps_a_long_base64url_code_intact()
        {
            var code = new string('A', 2000) + "-_";
            Assert.Equal("https://acme.example.com/account/reset-password?code=" + code, Builder().ResetPassword(code));
        }

        [Fact]
        public void ConfirmEmailChange_refuses_a_null_email()
            => Assert.Equal("email", Assert.Throws<ArgumentNullException>(() => Builder().ConfirmEmailChange("u1", null!, "c")).ParamName);

        [Fact]
        public void ConfirmEmailChange_escapes_a_unicode_email()
            => Assert.Contains("&email=%C5%BC%C3%B3%C5%82w%40przyk%C5%82ad.pl&", Builder().ConfirmEmailChange("u1", "żółw@przykład.pl", "c"));

        [Fact]
        public void Register_is_not_an_api_or_identity_link() => AssertSpaLink(Builder().Register());

        [Fact]
        public void Register_has_no_query() => Assert.DoesNotContain("?", Builder().Register());

        [Fact]
        public void Register_on_a_prefixed_base_keeps_the_prefix()
            => Assert.Equal("https://acme.example.com/app/account/register", Raw("https://acme.example.com/app").Register());

        [Fact]
        public void Manage_is_not_an_api_or_identity_link() => AssertSpaLink(Builder().Manage());

        [Fact]
        public void Manage_has_no_query() => Assert.DoesNotContain("?", Builder().Manage());

        [Fact]
        public void Manage_on_a_base_with_trailing_slashes_has_one_slash()
            => Assert.Equal("https://acme.example.com/account/manage", Raw("https://acme.example.com//").Manage());

        [Fact]
        public void Login_is_not_an_api_or_identity_link() => AssertSpaLink(Builder().Login());

        [Fact]
        public void Login_with_a_nested_spa_login_path_is_used_verbatim()
            => Assert.Equal("https://acme.example.com/pl/konto/logowanie", Builder("/pl/konto/logowanie").Login());

        [Fact]
        public void Login_on_a_prefixed_base_keeps_the_prefix()
            => Assert.Equal("https://acme.example.com/app/account/login", Raw("https://acme.example.com/app/").Login());

        [Fact]
        public void StripeOnboardingRefresh_is_not_an_api_or_identity_link() => AssertSpaLink(Builder().StripeOnboardingRefresh());

        [Fact]
        public void StripeOnboardingRefresh_ignores_the_spa_login_path()
            => Assert.Equal("https://acme.example.com/admin/payments/onboarding-refresh", Builder("/signin").StripeOnboardingRefresh());

        [Fact]
        public void StripeOnboardingRefresh_on_a_prefixed_base_keeps_the_prefix()
            => Assert.Equal("https://acme.example.com/app/admin/payments/onboarding-refresh", Raw("https://acme.example.com/app").StripeOnboardingRefresh());

        [Fact]
        public void LoginLanding_is_not_an_api_or_identity_link() => AssertSpaLink(Builder().LoginLanding());

        [Fact]
        public void LoginLanding_has_no_query() => Assert.DoesNotContain("?", Builder().LoginLanding());

        [Fact]
        public void LoginLanding_on_a_base_with_trailing_slashes_has_one_slash()
            => Assert.Equal("https://acme.example.com/login", Raw("https://acme.example.com///").LoginLanding());

        [Fact]
        public void Logout_is_not_an_api_or_identity_link() => AssertSpaLink(Builder().Logout());

        [Fact]
        public void Logout_ignores_the_spa_login_path()
            => Assert.Equal("https://acme.example.com/logout", Builder("/signin").Logout());

        [Fact]
        public void Logout_on_a_prefixed_base_with_trailing_slashes_keeps_the_prefix_and_one_slash()
            => Assert.Equal("https://acme.example.com/app/logout", Raw("https://acme.example.com/app//").Logout());

        // Third edge per parameterless link (rule 11 catch-up: these links have no rejection path).

        [Fact]
        public void Register_on_a_base_with_a_port_keeps_the_port()
            => Assert.Equal("https://localhost:5173/account/register", Raw("https://localhost:5173").Register());

        [Fact]
        public void Manage_on_an_empty_base_is_root_relative()
            => Assert.Equal("/account/manage", Raw("").Manage());

        [Fact]
        public void Login_on_an_empty_base_is_the_root_relative_spa_login_path()
            => Assert.Equal("/account/login", Raw("").Login());

        [Fact]
        public void StripeOnboardingRefresh_on_an_empty_base_is_root_relative()
            => Assert.Equal("/admin/payments/onboarding-refresh", Raw("").StripeOnboardingRefresh());

        [Fact]
        public void LoginLanding_on_an_empty_base_is_root_relative()
            => Assert.Equal("/login", Raw("").LoginLanding());

        [Fact]
        public void Logout_on_an_empty_base_is_root_relative()
            => Assert.Equal("/logout", Raw("").Logout());
    }
}
