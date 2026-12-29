using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    /// <summary>
    /// LastSignInAtUtc, written by <see cref="MyHub.VideoHosting.Services.IdP.AccountSignInService"/> on a
    /// successful interactive sign-in only (password, authenticator code, recovery code), over the real Identity stack.
    /// </summary>
    public class LastSignInTests
    {
        private const string Password = IdentityServiceHarness.Password;
        private static readonly DateTimeOffset At = TestClock.Start.AddHours(3);

        private static async Task<(IdentityServiceHarness H, MyHubUser User, string Key)> PartiallySignedInAsync()
        {
            var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("2fa@example.com");
            var key = await h.EnableAuthenticatorAsync(user);
            using (var earlier = h.Provider.CreateScope())
            {
                var signIn = earlier.ServiceProvider.GetRequiredService<SignInManager<MyHubUser>>();
                signIn.Context = h.Http;
                Assert.True((await signIn.PasswordSignInAsync(user, Password, false, false)).RequiresTwoFactor);
            }
            // TOTP codes are computed from the real clock: pin the harness clock to it, not to a fixed date.
            h.Clock.Set(DateTimeOffset.UtcNow);
            return (h, user, key);
        }

        // ---------------- PasswordSignInAsync ----------------

        [Fact]
        public async Task PasswordSignIn_that_succeeds_stores_the_sign_in_time()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");
            h.Clock.Set(At);

            Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().PasswordSignInAsync("viewer@example.com", Password, false, null));

            Assert.Equal(At.UtcDateTime, (await h.StoredAsync(user)).LastSignInAtUtc);
        }

        [Fact]
        public async Task PasswordSignIn_with_a_wrong_password_stores_nothing()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");

            Assert.Equal(AccountSignInStatus.InvalidCredentials, await h.SignInService().PasswordSignInAsync("viewer@example.com", "Wrong!Passw0rd", false, null));

            Assert.Null((await h.StoredAsync(user)).LastSignInAtUtc);
        }

        [Fact]
        public async Task PasswordSignIn_of_an_unconfirmed_account_stores_nothing()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("new@example.com", confirmed: false);

            Assert.Equal(AccountSignInStatus.EmailNotConfirmed, await h.SignInService().PasswordSignInAsync("new@example.com", Password, false, null));

            Assert.Null((await h.StoredAsync(user)).LastSignInAtUtc);
        }

        [Fact]
        public async Task PasswordSignIn_that_stops_at_the_two_factor_step_stores_nothing()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("2fa@example.com");
            await h.EnableAuthenticatorAsync(user);

            Assert.Equal(AccountSignInStatus.TwoFactorRequired, await h.SignInService().PasswordSignInAsync("2fa@example.com", Password, false, null));

            Assert.Null((await h.StoredAsync(user)).LastSignInAtUtc);
        }

        [Fact]
        public async Task PasswordSignIn_keeps_the_security_stamp_and_revokes_no_other_session()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");
            var stampBefore = (await h.StoredAsync(user)).SecurityStamp;

            Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().PasswordSignInAsync("viewer@example.com", Password, false, null));

            var stored = await h.StoredAsync(user);
            Assert.NotNull(stored.LastSignInAtUtc);
            Assert.Equal(stampBefore, stored.SecurityStamp);
            Assert.Empty(h.RefreshTokens.Calls);
        }

        [Fact]
        public async Task PasswordSignIn_a_second_time_later_stores_the_later_time()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");
            h.Clock.Set(At);
            await h.SignInService().PasswordSignInAsync("viewer@example.com", Password, false, null);
            await h.SignIn.SignOutAsync();
            h.Clock.Advance(TimeSpan.FromDays(2));

            Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().PasswordSignInAsync("viewer@example.com", Password, false, null));

            Assert.Equal(At.AddDays(2).UtcDateTime, (await h.StoredAsync(user)).LastSignInAtUtc);
        }

        [Fact]
        public async Task PasswordSignIn_of_the_user_already_signed_in_is_not_a_new_sign_in()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("viewer@example.com");
            h.Clock.Set(At);
            await h.SignInService().PasswordSignInAsync("viewer@example.com", Password, false, null);
            h.Clock.Advance(TimeSpan.FromMinutes(1));

            // The double submit answers SignedIn without signing in again.
            Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().PasswordSignInAsync("viewer@example.com", Password, false, null));

            Assert.Equal(At.UtcDateTime, (await h.StoredAsync(user)).LastSignInAtUtc);
        }

        // ---------------- TwoFactorSignInAsync ----------------

        [Fact]
        public async Task TwoFactorSignIn_with_a_valid_code_stores_the_sign_in_time()
        {
            var (h, user, key) = await PartiallySignedInAsync();
            using (h)
            {
                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().TwoFactorSignInAsync(TotpCode.Compute(key), false, false, null));

                Assert.Equal(h.Clock.UtcNow, (await h.StoredAsync(user)).LastSignInAtUtc);
            }
        }

        [Fact]
        public async Task TwoFactorSignIn_with_a_wrong_code_stores_nothing()
        {
            var (h, user, key) = await PartiallySignedInAsync();
            using (h)
            {
                Assert.Equal(AccountSignInStatus.InvalidTwoFactorCode, await h.SignInService().TwoFactorSignInAsync(TotpCode.Wrong(key), false, false, null));

                Assert.Null((await h.StoredAsync(user)).LastSignInAtUtc);
            }
        }

        [Fact]
        public async Task TwoFactorSignIn_without_the_partial_cookie_stores_nothing_for_anyone()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("2fa@example.com");

            Assert.Equal(AccountSignInStatus.TwoFactorSessionExpired, await h.SignInService().TwoFactorSignInAsync("123456", false, false, null));

            Assert.Null((await h.StoredAsync(user)).LastSignInAtUtc);
        }

        [Fact]
        public async Task TwoFactorSignIn_keeps_the_security_stamp()
        {
            var (h, user, key) = await PartiallySignedInAsync();
            using (h)
            {
                var stampBefore = (await h.StoredAsync(user)).SecurityStamp;

                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().TwoFactorSignInAsync(TotpCode.Compute(key), false, rememberBrowser: true, null));

                var stored = await h.StoredAsync(user);
                Assert.NotNull(stored.LastSignInAtUtc);
                Assert.Equal(stampBefore, stored.SecurityStamp);
            }
        }

        [Fact]
        public async Task TwoFactorSignIn_with_a_code_with_a_space_and_a_dash_stores_the_sign_in_time()
        {
            var (h, user, key) = await PartiallySignedInAsync();
            using (h)
            {
                var code = TotpCode.Compute(key);
                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().TwoFactorSignInAsync($" {code[..3]}-{code[3..]}", false, false, null));

                Assert.Equal(h.Clock.UtcNow, (await h.StoredAsync(user)).LastSignInAtUtc);
            }
        }

        // ---------------- RecoveryCodeSignInAsync ----------------

        private static async Task<string> RecoveryCodeAsync(IdentityServiceHarness h, MyHubUser user)
            => (await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(await h.ReloadAsync(user), 10))!.First();

        [Fact]
        public async Task RecoveryCodeSignIn_with_a_valid_code_stores_the_sign_in_time()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                var code = await RecoveryCodeAsync(h, user);

                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().RecoveryCodeSignInAsync(code, null));

                Assert.Equal(h.Clock.UtcNow, (await h.StoredAsync(user)).LastSignInAtUtc);
            }
        }

        [Fact]
        public async Task RecoveryCodeSignIn_with_a_wrong_code_stores_nothing()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                await RecoveryCodeAsync(h, user);

                Assert.Equal(AccountSignInStatus.InvalidRecoveryCode, await h.SignInService().RecoveryCodeSignInAsync("NOTAC-ODE00", null));

                Assert.Null((await h.StoredAsync(user)).LastSignInAtUtc);
            }
        }

        [Fact]
        public async Task RecoveryCodeSignIn_without_the_partial_cookie_stores_nothing_for_anyone()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("2fa@example.com");

            Assert.Equal(AccountSignInStatus.TwoFactorSessionExpired, await h.SignInService().RecoveryCodeSignInAsync("ABCDE-12345", null));

            Assert.Null((await h.StoredAsync(user)).LastSignInAtUtc);
        }

        [Fact]
        public async Task RecoveryCodeSignIn_keeps_the_security_stamp_and_revokes_no_other_session()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                var code = await RecoveryCodeAsync(h, user);
                var stampBefore = (await h.StoredAsync(user)).SecurityStamp;

                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().RecoveryCodeSignInAsync(code, null));

                var stored = await h.StoredAsync(user);
                Assert.NotNull(stored.LastSignInAtUtc);
                Assert.Equal(stampBefore, stored.SecurityStamp);
                Assert.Empty(h.RefreshTokens.Calls);
            }
        }

        [Fact]
        public async Task RecoveryCodeSignIn_with_a_code_already_used_keeps_the_first_sign_in_time()
        {
            var (h, user, _) = await PartiallySignedInAsync();
            using (h)
            {
                var code = await RecoveryCodeAsync(h, user);
                Assert.Equal(AccountSignInStatus.SignedIn, await h.SignInService().RecoveryCodeSignInAsync(code, null));
                var first = (await h.StoredAsync(user)).LastSignInAtUtc;
                h.Clock.Advance(TimeSpan.FromMinutes(5));

                // Signed out and back at the second step with the spent code.
                await h.SignIn.SignOutAsync();
                using (var again = h.Provider.CreateScope())
                {
                    var signIn = again.ServiceProvider.GetRequiredService<SignInManager<MyHubUser>>();
                    signIn.Context = h.Http;
                    Assert.True((await signIn.PasswordSignInAsync(await h.ReloadAsync(user), Password, false, false)).RequiresTwoFactor);
                }
                Assert.Equal(AccountSignInStatus.InvalidRecoveryCode, await h.SignInService().RecoveryCodeSignInAsync(code, null));

                Assert.Equal(first, (await h.StoredAsync(user)).LastSignInAtUtc);
            }
        }
    }
}
