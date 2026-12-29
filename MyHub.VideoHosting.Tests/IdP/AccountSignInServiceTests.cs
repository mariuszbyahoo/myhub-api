using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // Test backfill (batch 3): AccountSignInService over the real Identity stack (IdentityServiceHarness).
    public class AccountSignInServiceTests
    {
        private const string Password = IdentityServiceHarness.Password;

        private static async Task<(IdentityServiceHarness H, MyHubUser User, string Key)> PartiallySignedInAsync()
        {
            var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("2fa@example.com");
            var key = await h.EnableAuthenticatorAsync(user);
            // The password step runs in an earlier request: its own SignInManager, which caches the 2FA user.
            using (var earlier = h.Provider.CreateScope())
            {
                var signIn = earlier.ServiceProvider.GetRequiredService<SignInManager<MyHubUser>>();
                signIn.Context = h.Http;
                Assert.True((await signIn.PasswordSignInAsync(user, Password, false, false)).RequiresTwoFactor);
            }
            h.Jar.Log.Clear();
            return (h, user, key);
        }

        // ---------------- GetSessionAsync ----------------

        [Fact]
        public async Task GetSession_of_a_signed_in_user_reports_the_email_and_its_confirmation()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");
            await h.SignIn.SignInAsync(user, false);

            Assert.Equal(new AccountSessionInfo(true, "viewer@example.com", false, true), await h.SignInService().GetSessionAsync());
        }

        [Fact]
        public async Task GetSession_with_the_cookie_of_a_deleted_user_is_not_authenticated()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, false);
            await h.Users.DeleteAsync(user);

            Assert.Equal(new AccountSessionInfo(false, null, false, null), await h.SignInService().GetSessionAsync());
        }

        [Fact]
        public async Task GetSession_half_way_through_2fa_is_pending_but_not_authenticated()
        {
            var (h, _, _) = await PartiallySignedInAsync();
            using (h)
                Assert.Equal(new AccountSessionInfo(false, null, true, null), await h.SignInService().GetSessionAsync());
        }

        [Fact]
        public async Task GetSession_of_a_signed_in_user_with_an_unconfirmed_email_says_so()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("new@example.com", confirmed: false);
            await h.SignIn.SignInAsync(user, false);

            Assert.False((await h.SignInService().GetSessionAsync()).EmailConfirmed);
        }

        // ---------------- GetTwoFactorUserIdAsync ----------------

        [Fact]
        public async Task GetTwoFactorUserId_returns_the_user_of_the_partial_cookie()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
                Assert.Equal(user.Id, await h.SignInService().GetTwoFactorUserIdAsync());
        }

        [Fact]
        public async Task GetTwoFactorUserId_without_a_partial_cookie_is_null()
        {
            using var h = new IdentityServiceHarness();

            Assert.Null(await h.SignInService().GetTwoFactorUserIdAsync());
        }

        [Fact]
        public async Task GetTwoFactorUserId_for_a_user_deleted_after_the_password_step_is_null()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                await h.Users.DeleteAsync(user);
                Assert.Null(await h.SignInService().GetTwoFactorUserIdAsync());
            }
        }

        [Fact]
        public async Task GetTwoFactorUserId_ignores_a_full_application_cookie()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, false);

            Assert.Null(await h.SignInService().GetTwoFactorUserIdAsync());
        }

        // ---------------- PasswordSignInAsync ----------------

        [Fact]
        public async Task PasswordSignIn_with_the_right_password_signs_in()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync("viewer@example.com");

            Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().PasswordSignInAsync("viewer@example.com", Password, false, null));
            Assert.True(h.Jar.Has(IdentityConstants.ApplicationScheme));
        }

        [Fact]
        public async Task PasswordSignIn_with_a_wrong_password_is_invalid_and_counts_the_failure()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");

            Assert.Equal(AccountSignInStatus.InvalidCredentials, await h.SignInService().PasswordSignInAsync("viewer@example.com", "wrong", false, null));
            Assert.False(h.Jar.Has(IdentityConstants.ApplicationScheme));
            Assert.Equal(1, await h.Users.GetAccessFailedCountAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task PasswordSignIn_with_an_unknown_email_is_invalid_credentials()
        {
            using var h = new IdentityServiceHarness();

            Assert.Equal(AccountSignInStatus.InvalidCredentials, await h.SignInService().PasswordSignInAsync("nobody@example.com", Password, false, null));
            Assert.Empty(h.Jar.Log);
        }

        [Fact]
        public async Task PasswordSignIn_of_a_locked_account_is_invalid_even_with_the_right_password()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");
            await h.LockOutAsync(user);

            Assert.Equal(AccountSignInStatus.InvalidCredentials, await h.SignInService().PasswordSignInAsync("viewer@example.com", Password, false, null));
            Assert.False(h.Jar.Has(IdentityConstants.ApplicationScheme));
        }

        [Fact]
        public async Task PasswordSignIn_of_an_unconfirmed_account_with_the_right_password_is_email_not_confirmed()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync("new@example.com", confirmed: false);

            Assert.Equal(AccountSignInStatus.EmailNotConfirmed, await h.SignInService().PasswordSignInAsync("new@example.com", Password, false, null));
            Assert.False(h.Jar.Has(IdentityConstants.ApplicationScheme));
        }

        [Fact]
        public async Task PasswordSignIn_of_an_unconfirmed_account_with_a_wrong_password_is_invalid_and_counted()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("new@example.com", confirmed: false);

            Assert.Equal(AccountSignInStatus.InvalidCredentials, await h.SignInService().PasswordSignInAsync("new@example.com", "wrong", false, null));
            Assert.Equal(1, await h.Users.GetAccessFailedCountAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task PasswordSignIn_with_2fa_requires_the_second_step_and_issues_only_the_partial_cookie()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("2fa@example.com");
            await h.EnableAuthenticatorAsync(user);

            Assert.Equal(AccountSignInStatus.TwoFactorRequired, await h.SignInService().PasswordSignInAsync("2fa@example.com", Password, false, null));
            Assert.True(h.Jar.Has(IdentityConstants.TwoFactorUserIdScheme));
            Assert.False(h.Jar.Has(IdentityConstants.ApplicationScheme));
        }

        [Fact]
        public async Task PasswordSignIn_when_already_signed_in_as_that_user_is_signed_in_without_a_new_cookie()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");
            await h.SignIn.SignInAsync(user, false);
            h.Jar.Log.Clear();

            Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().PasswordSignInAsync("viewer@example.com", "even-a-wrong-one", false, null));
            Assert.Empty(h.Jar.Log);
        }

        [Fact]
        public async Task PasswordSignIn_trims_the_email_and_matches_it_case_insensitively()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync("viewer@example.com");

            Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().PasswordSignInAsync("  Viewer@Example.COM ", Password, false, null));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public async Task PasswordSignIn_with_a_blank_email_is_invalid_credentials(string? email)
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync();

            Assert.Equal(AccountSignInStatus.InvalidCredentials, await h.SignInService().PasswordSignInAsync(email!, Password, false, null));
        }

        [Fact]
        public async Task PasswordSignIn_with_a_null_password_is_invalid_and_counted()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");

            Assert.Equal(AccountSignInStatus.InvalidCredentials, await h.SignInService().PasswordSignInAsync("viewer@example.com", null!, false, null));
            Assert.Equal(1, await h.Users.GetAccessFailedCountAsync(await h.ReloadAsync(user)));
        }

        // ---------------- TwoFactorSignInAsync ----------------

        [Fact]
        public async Task TwoFactorSignIn_with_a_valid_code_signs_in()
        {
            var (h, _, key) = await PartiallySignedInAsync();
            using (h)
            {
                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().TwoFactorSignInAsync(TotpCode.Compute(key), false, false, null));
                Assert.True(h.Jar.Has(IdentityConstants.ApplicationScheme));
            }
        }

        [Fact]
        public async Task TwoFactorSignIn_without_the_partial_cookie_is_session_expired()
        {
            using var h = new IdentityServiceHarness();

            Assert.Equal(AccountSignInStatus.TwoFactorSessionExpired, await h.SignInService().TwoFactorSignInAsync("123456", false, false, null));
        }

        [Fact]
        public async Task TwoFactorSignIn_with_a_wrong_code_is_invalid_and_counts_the_failure()
        {
            var (h, user, key) = await PartiallySignedInAsync();
            using (h)
            {
                Assert.Equal(AccountSignInStatus.InvalidTwoFactorCode, await h.SignInService().TwoFactorSignInAsync(TotpCode.Wrong(key), false, false, null));
                Assert.False(h.Jar.Has(IdentityConstants.ApplicationScheme));
                Assert.Equal(1, await h.Users.GetAccessFailedCountAsync(await h.ReloadAsync(user)));
            }
        }

        [Fact]
        public async Task TwoFactorSignIn_accepts_a_code_with_a_space_and_a_dash()
        {
            var (h, _, key) = await PartiallySignedInAsync();
            using (h)
            {
                var code = TotpCode.Compute(key);
                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().TwoFactorSignInAsync($" {code[..3]}-{code[3..]}", false, false, null));
            }
        }

        [Fact]
        public async Task TwoFactorSignIn_with_remember_browser_sets_the_remember_me_cookie()
        {
            var (h, _, key) = await PartiallySignedInAsync();
            using (h)
            {
                await h.SignInService().TwoFactorSignInAsync(TotpCode.Compute(key), false, rememberBrowser: true, null);
                Assert.True(h.Jar.Has(IdentityConstants.TwoFactorRememberMeScheme));
            }
        }

        [Fact]
        public async Task TwoFactorSignIn_failure_that_locks_the_account_alerts_the_owner()
        {
            var (h, user, key) = await PartiallySignedInAsync();
            using (h)
            {
                for (var i = 0; i < IdentityServiceHarness.MaxFailedAttempts; i++)
                    await h.SignInService().TwoFactorSignInAsync(TotpCode.Wrong(key), false, false, "203.0.113.5");

                Assert.True(await h.Users.IsLockedOutAsync(await h.ReloadAsync(user)));
                Assert.Equal("2fa@example.com", Assert.Single(await h.WaitForMailsAsync(1)).To);
            }
        }

        // ---------------- RecoveryCodeSignInAsync ----------------

        private static async Task<string> RecoveryCodeAsync(IdentityServiceHarness h, MyHubUser user)
            => (await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(await h.ReloadAsync(user), 10))!.First();

        [Fact]
        public async Task RecoveryCodeSignIn_with_a_valid_code_signs_in_and_spends_it()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                var code = await RecoveryCodeAsync(h, user);

                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().RecoveryCodeSignInAsync(code, null));
                Assert.Equal(9, await h.Users.CountRecoveryCodesAsync(await h.ReloadAsync(user)));
            }
        }

        [Fact]
        public async Task RecoveryCodeSignIn_without_the_partial_cookie_is_session_expired()
        {
            using var h = new IdentityServiceHarness();

            Assert.Equal(AccountSignInStatus.TwoFactorSessionExpired, await h.SignInService().RecoveryCodeSignInAsync("ABCDE-12345", null));
        }

        [Fact]
        public async Task RecoveryCodeSignIn_with_a_wrong_code_is_invalid_and_spends_nothing()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                await RecoveryCodeAsync(h, user);

                Assert.Equal(AccountSignInStatus.InvalidRecoveryCode, await h.SignInService().RecoveryCodeSignInAsync("NOTAC-ODE00", null));
                Assert.Equal(10, await h.Users.CountRecoveryCodesAsync(await h.ReloadAsync(user)));
                Assert.False(h.Jar.Has(IdentityConstants.ApplicationScheme));
            }
        }

        [Fact]
        public async Task RecoveryCodeSignIn_with_a_code_already_used_is_invalid()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                var code = await RecoveryCodeAsync(h, user);
                await h.Users.RedeemTwoFactorRecoveryCodeAsync(await h.ReloadAsync(user), code);

                Assert.Equal(AccountSignInStatus.InvalidRecoveryCode, await h.SignInService().RecoveryCodeSignInAsync(code, null));
            }
        }

        [Fact]
        public async Task RecoveryCodeSignIn_with_the_last_remaining_code_signs_in_and_leaves_none()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                var code = (await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(await h.ReloadAsync(user), 1))!.Single();

                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().RecoveryCodeSignInAsync(code, null));
                Assert.Equal(0, await h.Users.CountRecoveryCodesAsync(await h.ReloadAsync(user)));
            }
        }

        [Fact]
        public async Task RecoveryCodeSignIn_ignores_spaces_typed_into_the_code()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                var code = await RecoveryCodeAsync(h, user);

                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().RecoveryCodeSignInAsync($" {code[..3]} {code[3..]} ", null));
            }
        }
    }
}
