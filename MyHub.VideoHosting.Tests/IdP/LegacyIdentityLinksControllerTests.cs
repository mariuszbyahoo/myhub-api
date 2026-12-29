using System;
using MyHub.VideoHosting.API.Controllers;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // The old /Identity/Account email links, called directly: each redirects to its SPA route, never anywhere else.
    // The HTTP boundary (routing, case, no-store) is LegacyIdentityLinksTests in the integration suite.
    public class LegacyIdentityLinksControllerTests
    {
        private static readonly LegacyIdentityLinksController Controller = new(AccountLinkBuilderTests.Builder());

        private static string Location(IActionResult result)
        {
            var redirect = Assert.IsType<RedirectResult>(result);
            Assert.False(redirect.Permanent);
            return redirect.Url;
        }

        private static void AssertOnSpaWithOneOfEachParameter(string location, params string[] names)
        {
            var uri = new Uri(location);
            Assert.Equal("acme.example.com", uri.Host);
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal(names, query.AllKeys);
        }

        [Fact]
        public void ConfirmEmail_cannot_be_turned_into_a_redirect_elsewhere_by_its_values()
        {
            var location = Location(Controller.ConfirmEmail("u1&returnUrl=https://evil.test", "c0de"));

            AssertOnSpaWithOneOfEachParameter(location, "userId", "code");
            Assert.DoesNotContain("evil.test/", location);
        }

        [Fact]
        public void ResetPassword_cannot_be_turned_into_a_redirect_elsewhere_by_its_code()
        {
            var location = Location(Controller.ResetPassword("c0de&returnUrl=https://evil.test"));

            AssertOnSpaWithOneOfEachParameter(location, "code");
        }

        [Fact]
        public void ResetPassword_without_a_code_still_lands_on_the_spa_screen()
            => Assert.Equal("https://acme.example.com/account/reset-password?code=", Location(Controller.ResetPassword(null)));

        [Fact]
        public void ResetPassword_keeps_a_base64url_code_unescaped()
            => Assert.Equal("https://acme.example.com/account/reset-password?code=Q2Y_x-9", Location(Controller.ResetPassword("Q2Y_x-9")));

        [Fact]
        public void ConfirmEmailChange_redirects_to_the_spa_route_with_every_value()
            => Assert.Equal("https://acme.example.com/account/confirm-email-change?userId=u1&email=x%2By%40example.com&code=c0de",
                Location(Controller.ConfirmEmailChange("u1", "x+y@example.com", "c0de")));

        [Fact]
        public void ConfirmEmailChange_cannot_be_turned_into_a_redirect_elsewhere_by_its_values()
        {
            var location = Location(Controller.ConfirmEmailChange("u1", "a@b.c&returnUrl=https://evil.test", "c0de"));

            AssertOnSpaWithOneOfEachParameter(location, "userId", "email", "code");
        }

        [Fact]
        public void ConfirmEmailChange_with_every_value_missing_keeps_all_three_parameters_empty()
            => Assert.Equal("https://acme.example.com/account/confirm-email-change?userId=&email=&code=",
                Location(Controller.ConfirmEmailChange(null, null, null)));
    }
}
