using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Identity;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // Test backfill (batch 3): AccountManageService over the real Identity stack (IdentityServiceHarness).
    public class AccountManageServiceTests
    {
        private const string Password = IdentityServiceHarness.Password;
        private const string NewPassword = "Changed!Passw0rd-2";
        private const string Missing = "00000000-0000-0000-0000-00000000dead";

        private static bool SignedInAgain(IdentityServiceHarness h)
            => h.Jar.Log.Contains(("signin", IdentityConstants.ApplicationScheme));

        // ---------------- GetSignedInUserIdAsync ----------------

        [Fact]
        public async Task GetSignedInUserId_returns_the_id_of_the_application_cookie_user()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, isPersistent: false);

            Assert.Equal(user.Id, await h.ManageService().GetSignedInUserIdAsync());
        }

        [Fact]
        public async Task GetSignedInUserId_is_null_for_an_anonymous_request()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync();

            Assert.Null(await h.ManageService().GetSignedInUserIdAsync());
        }

        [Fact]
        public async Task GetSignedInUserId_is_null_when_the_cookie_user_was_deleted()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, isPersistent: false);
            await h.Users.DeleteAsync(user);

            Assert.Null(await h.ManageService().GetSignedInUserIdAsync());
        }

        [Fact]
        public async Task GetSignedInUserId_ignores_a_partial_two_factor_cookie()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            h.Jar.Set(IdentityConstants.TwoFactorUserIdScheme,
                new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, user.Id) }, IdentityConstants.TwoFactorUserIdScheme)));

            Assert.Null(await h.ManageService().GetSignedInUserIdAsync());
        }

        [Fact]
        public async Task GetSignedInUserId_is_null_for_an_application_principal_without_a_user_id_claim()
        {
            using var h = new IdentityServiceHarness();
            h.Jar.Set(IdentityConstants.ApplicationScheme,
                new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Email, "x@example.com") }, IdentityConstants.ApplicationScheme)));

            Assert.Null(await h.ManageService().GetSignedInUserIdAsync());
        }

        // ---------------- GetProfileAsync ----------------

        [Fact]
        public async Task GetProfile_reports_email_confirmation_phone_password_and_2fa()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("profile@example.com");
            await h.Users.SetPhoneNumberAsync(user, "+48 600 100 200");

            var profile = await h.ManageService().GetProfileAsync(user.Id);

            Assert.Equal(new AccountProfileInfo("profile@example.com", true, "+48 600 100 200", true, false), profile);
        }

        [Fact]
        public async Task GetProfile_of_an_unknown_user_is_null()
        {
            using var h = new IdentityServiceHarness();

            Assert.Null(await h.ManageService().GetProfileAsync(Missing));
        }

        [Fact]
        public async Task GetProfile_of_an_account_without_password_or_email_reports_false_and_empty()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("nopass@example.com", password: null);
            await h.Users.SetEmailAsync(user, null);

            var profile = await h.ManageService().GetProfileAsync(user.Id);

            Assert.Equal(string.Empty, profile!.Email);
            Assert.False(profile.HasPassword);
            Assert.Null(profile.PhoneNumber);
        }

        [Fact]
        public async Task GetProfile_reports_2fa_once_it_is_enabled()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);

            Assert.True((await h.ManageService().GetProfileAsync(user.Id))!.TwoFactorEnabled);
        }

        // ---------------- SetPhoneNumberAsync ----------------

        [Fact]
        public async Task SetPhoneNumber_stores_the_number_and_refreshes_the_signed_in_cookie()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, isPersistent: false);
            h.Jar.Log.Clear();

            var result = await h.ManageService().SetPhoneNumberAsync(user.Id, "+48 600 100 200");

            Assert.True(result.Succeeded);
            Assert.Equal("+48 600 100 200", (await h.ReloadAsync(user)).PhoneNumber);
            Assert.True(SignedInAgain(h));
        }

        [Fact]
        public async Task SetPhoneNumber_for_an_unknown_user_throws_and_stores_nothing()
        {
            using var h = new IdentityServiceHarness();

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.ManageService().SetPhoneNumberAsync(Missing, "123"));
        }

        [Fact]
        public async Task SetPhoneNumber_to_the_same_number_succeeds_without_rotating_the_security_stamp()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.Users.SetPhoneNumberAsync(user, "123");
            var stamp = (await h.ReloadAsync(user)).SecurityStamp;

            Assert.True((await h.ManageService().SetPhoneNumberAsync(user.Id, " 123 ")).Succeeded);

            Assert.Equal(stamp, (await h.ReloadAsync(user)).SecurityStamp);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public async Task SetPhoneNumber_with_a_blank_value_clears_the_number(string? blank)
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.Users.SetPhoneNumberAsync(user, "123");

            Assert.True((await h.ManageService().SetPhoneNumberAsync(user.Id, blank)).Succeeded);

            Assert.Null((await h.ReloadAsync(user)).PhoneNumber);
        }

        [Fact]
        public async Task SetPhoneNumber_trims_the_number_before_storing_it()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await h.ManageService().SetPhoneNumberAsync(user.Id, "  +48 123  ");

            Assert.Equal("+48 123", (await h.ReloadAsync(user)).PhoneNumber);
        }

        // ---------------- VerifyCurrentPasswordAsync ----------------

        [Fact]
        public async Task VerifyCurrentPassword_accepts_the_right_password_and_clears_earlier_failures()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.Users.AccessFailedAsync(user);

            Assert.True(await h.ManageService().VerifyCurrentPasswordAsync(user.Id, Password, "203.0.113.1"));

            Assert.Equal(0, await h.Users.GetAccessFailedCountAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task VerifyCurrentPassword_refuses_a_wrong_password_and_counts_the_failure()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            Assert.False(await h.ManageService().VerifyCurrentPasswordAsync(user.Id, "wrong", null));

            Assert.Equal(1, await h.Users.GetAccessFailedCountAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task VerifyCurrentPassword_refuses_even_the_right_password_while_locked_out()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.LockOutAsync(user);

            Assert.False(await h.ManageService().VerifyCurrentPasswordAsync(user.Id, Password, null));
        }

        [Fact]
        public async Task VerifyCurrentPassword_for_an_unknown_user_throws()
        {
            using var h = new IdentityServiceHarness();

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.ManageService().VerifyCurrentPasswordAsync(Missing, Password, null));
        }

        [Fact]
        public async Task VerifyCurrentPassword_with_a_null_password_is_refused_and_counted()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            Assert.False(await h.ManageService().VerifyCurrentPasswordAsync(user.Id, null!, null));

            Assert.Equal(1, await h.Users.GetAccessFailedCountAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task VerifyCurrentPassword_failure_that_locks_the_account_raises_the_lockout_alert_once()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("locked@example.com");
            var service = h.ManageService();

            for (var i = 0; i < IdentityServiceHarness.MaxFailedAttempts; i++)
                Assert.False(await service.VerifyCurrentPasswordAsync(user.Id, "wrong", null));

            Assert.True(await h.Users.IsLockedOutAsync(await h.ReloadAsync(user)));
            var mail = Assert.Single(await h.WaitForMailsAsync(1));
            Assert.Equal("locked@example.com", mail.To);
        }

        // ---------------- ChangePasswordAsync ----------------

        [Fact]
        public async Task ChangePassword_changes_it_and_revokes_every_other_refresh_family()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            var result = await h.ManageService().ChangePasswordAsync(user.Id, Password, NewPassword, "this-device-ltrt");

            Assert.True(result.Succeeded);
            Assert.True(await h.Users.CheckPasswordAsync(await h.ReloadAsync(user), NewPassword));
            var revoke = Assert.Single(h.RefreshTokens.Calls, c => c.Method.Name == "RevokeOtherFamilies");
            Assert.Equal(new object?[] { Guid.Parse(user.Id), "this-device-ltrt" }, revoke.Args);
        }

        [Fact]
        public async Task ChangePassword_with_a_wrong_current_password_fails_and_revokes_nothing()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            var result = await h.ManageService().ChangePasswordAsync(user.Id, "wrong", NewPassword, "ltrt");

            Assert.Contains(result.Errors, e => e.Code == "PasswordMismatch");
            Assert.Empty(h.RefreshTokens.Calls);
            Assert.True(await h.Users.CheckPasswordAsync(await h.ReloadAsync(user), Password));
        }

        [Fact]
        public async Task ChangePassword_for_an_unknown_user_throws()
        {
            using var h = new IdentityServiceHarness();

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.ManageService().ChangePasswordAsync(Missing, Password, NewPassword, null));
        }

        [Fact]
        public async Task ChangePassword_without_a_refresh_token_cookie_revokes_with_null()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await h.ManageService().ChangePasswordAsync(user.Id, Password, NewPassword, null);

            Assert.Null(Assert.Single(h.RefreshTokens.Calls).Args[1]);
        }

        [Fact]
        public async Task ChangePassword_to_a_password_breaking_the_policy_fails_and_keeps_the_old_one()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            var result = await h.ManageService().ChangePasswordAsync(user.Id, Password, "short", "ltrt");

            Assert.Contains(result.Errors, e => e.Code == "PasswordTooShort");
            Assert.Empty(h.RefreshTokens.Calls);
            Assert.True(await h.Users.CheckPasswordAsync(await h.ReloadAsync(user), Password));
        }

        [Fact]
        public async Task ChangePassword_refreshes_the_cookie_of_the_signed_in_browser()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, isPersistent: false);
            h.Jar.Log.Clear();

            await h.ManageService().ChangePasswordAsync(user.Id, Password, NewPassword, "ltrt");

            Assert.True(SignedInAgain(h));
        }

        // ---------------- GetTwoFactorAsync ----------------

        [Fact]
        public async Task GetTwoFactor_reports_enabled_and_the_recovery_codes_left()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);
            var codes = (await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))!.ToList();
            await h.Users.RedeemTwoFactorRecoveryCodeAsync(user, codes[0]);

            Assert.Equal(new AccountTwoFactorInfo(true, 9, false), await h.ManageService().GetTwoFactorAsync(user.Id));
        }

        [Fact]
        public async Task GetTwoFactor_for_an_unknown_user_throws()
        {
            using var h = new IdentityServiceHarness();

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.ManageService().GetTwoFactorAsync(Missing));
        }

        [Fact]
        public async Task GetTwoFactor_of_a_fresh_account_is_off_with_no_codes()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            Assert.Equal(new AccountTwoFactorInfo(false, 0, false), await h.ManageService().GetTwoFactorAsync(user.Id));
        }

        [Fact]
        public async Task GetTwoFactor_reports_a_remembered_browser()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);
            await h.SignIn.RememberTwoFactorClientAsync(user);

            Assert.True((await h.ManageService().GetTwoFactorAsync(user.Id)).BrowserRemembered);
        }

        // ---------------- GetOrCreateAuthenticatorAsync ----------------

        [Fact]
        public async Task GetOrCreateAuthenticator_creates_a_key_and_returns_it_grouped_and_in_the_otpauth_uri()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("totp@example.com");

            var setup = await h.ManageService().GetOrCreateAuthenticatorAsync(user.Id, "MyHub");

            var key = await h.Users.GetAuthenticatorKeyAsync(await h.ReloadAsync(user));
            Assert.False(string.IsNullOrEmpty(key));
            Assert.Equal(AccountManageService.FormatKey(key!), setup.SharedKey);
            Assert.Equal($"otpauth://totp/MyHub:totp@example.com?secret={key}&issuer=MyHub&digits=6", setup.AuthenticatorUri);
        }

        [Fact]
        public async Task GetOrCreateAuthenticator_for_an_unknown_user_throws()
        {
            using var h = new IdentityServiceHarness();

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.ManageService().GetOrCreateAuthenticatorAsync(Missing, "MyHub"));
        }

        [Fact]
        public async Task GetOrCreateAuthenticator_never_replaces_an_existing_key()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var service = h.ManageService();

            var first = await service.GetOrCreateAuthenticatorAsync(user.Id, "MyHub");
            var second = await service.GetOrCreateAuthenticatorAsync(user.Id, "MyHub");

            Assert.Equal(first, second);
        }

        [Fact]
        public async Task GetOrCreateAuthenticator_url_encodes_the_issuer_and_a_unicode_email()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("zolw@example.com");
            await h.Users.SetEmailAsync(user, "żółw@example.com");

            var setup = await h.ManageService().GetOrCreateAuthenticatorAsync(user.Id, "My Hub");

            Assert.StartsWith("otpauth://totp/My%20Hub:%C5%BC%C3%B3%C5%82w@example.com?secret=", setup.AuthenticatorUri);
            Assert.EndsWith("&issuer=My%20Hub&digits=6", setup.AuthenticatorUri);
        }

        // ---------------- VerifyAuthenticatorAsync ----------------

        [Fact]
        public async Task VerifyAuthenticator_with_a_valid_code_enables_2fa_and_returns_ten_recovery_codes()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.Users.ResetAuthenticatorKeyAsync(user);
            var key = (await h.Users.GetAuthenticatorKeyAsync(user))!;

            var verification = await h.ManageService().VerifyAuthenticatorAsync(user.Id, TotpCode.Compute(key));

            Assert.True(verification.Valid);
            Assert.Equal(AccountManageService.RecoveryCodeCount, verification.RecoveryCodes!.Count);
            Assert.True(await h.Users.GetTwoFactorEnabledAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task VerifyAuthenticator_with_a_wrong_code_leaves_2fa_off()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.Users.ResetAuthenticatorKeyAsync(user);
            var key = (await h.Users.GetAuthenticatorKeyAsync(user))!;

            Assert.Equal(new AuthenticatorVerification(false, null), await h.ManageService().VerifyAuthenticatorAsync(user.Id, TotpCode.Wrong(key)));

            Assert.False(await h.Users.GetTwoFactorEnabledAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task VerifyAuthenticator_without_a_key_is_refused()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            Assert.Equal(new AuthenticatorVerification(false, null), await h.ManageService().VerifyAuthenticatorAsync(user.Id, "123456"));
            Assert.False(await h.Users.GetTwoFactorEnabledAsync(await h.ReloadAsync(user)));
        }

        [Theory]
        [InlineData(" ")]
        [InlineData("-")]
        public async Task VerifyAuthenticator_accepts_a_code_split_by_a_space_or_a_dash(string separator)
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.Users.ResetAuthenticatorKeyAsync(user);
            var code = TotpCode.Compute((await h.Users.GetAuthenticatorKeyAsync(user))!);

            Assert.True((await h.ManageService().VerifyAuthenticatorAsync(user.Id, code[..3] + separator + code[3..])).Valid);
        }

        [Fact]
        public async Task VerifyAuthenticator_when_recovery_codes_exist_enables_2fa_without_new_codes()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.Users.ResetAuthenticatorKeyAsync(user);
            await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);
            var code = TotpCode.Compute((await h.Users.GetAuthenticatorKeyAsync(user))!);

            Assert.Equal(new AuthenticatorVerification(true, null), await h.ManageService().VerifyAuthenticatorAsync(user.Id, code));
            Assert.Equal(10, await h.Users.CountRecoveryCodesAsync(await h.ReloadAsync(user)));
        }

        // ---------------- DisableTwoFactorAsync ----------------

        [Fact]
        public async Task DisableTwoFactor_turns_2fa_off_and_keeps_the_key()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var key = await h.EnableAuthenticatorAsync(user);

            await h.ManageService().DisableTwoFactorAsync(user.Id);

            var reloaded = await h.ReloadAsync(user);
            Assert.False(await h.Users.GetTwoFactorEnabledAsync(reloaded));
            Assert.Equal(key, await h.Users.GetAuthenticatorKeyAsync(reloaded));
        }

        [Fact]
        public async Task DisableTwoFactor_for_an_unknown_user_throws()
        {
            using var h = new IdentityServiceHarness();

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.ManageService().DisableTwoFactorAsync(Missing));
        }

        [Fact]
        public async Task DisableTwoFactor_when_already_off_succeeds_and_stays_off()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await h.ManageService().DisableTwoFactorAsync(user.Id);

            Assert.False(await h.Users.GetTwoFactorEnabledAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task DisableTwoFactor_keeps_the_remaining_recovery_codes()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);
            await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);

            await h.ManageService().DisableTwoFactorAsync(user.Id);

            Assert.Equal(10, await h.Users.CountRecoveryCodesAsync(await h.ReloadAsync(user)));
        }

        // ---------------- ResetAuthenticatorAsync ----------------

        [Fact]
        public async Task ResetAuthenticator_replaces_the_key_turns_2fa_off_and_refreshes_the_cookie()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var oldKey = await h.EnableAuthenticatorAsync(user);
            await h.SignIn.SignInAsync(user, isPersistent: false);
            h.Jar.Log.Clear();

            await h.ManageService().ResetAuthenticatorAsync(user.Id);

            var reloaded = await h.ReloadAsync(user);
            Assert.NotEqual(oldKey, await h.Users.GetAuthenticatorKeyAsync(reloaded));
            Assert.False(await h.Users.GetTwoFactorEnabledAsync(reloaded));
            Assert.True(SignedInAgain(h));
        }

        [Fact]
        public async Task ResetAuthenticator_for_an_unknown_user_throws()
        {
            using var h = new IdentityServiceHarness();

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.ManageService().ResetAuthenticatorAsync(Missing));
        }

        [Fact]
        public async Task ResetAuthenticator_for_an_account_without_a_key_creates_one()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await h.ManageService().ResetAuthenticatorAsync(user.Id);

            Assert.False(string.IsNullOrEmpty(await h.Users.GetAuthenticatorKeyAsync(await h.ReloadAsync(user))));
        }

        [Fact]
        public async Task ResetAuthenticator_makes_codes_of_the_old_key_invalid()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var oldKey = await h.EnableAuthenticatorAsync(user);

            await h.ManageService().ResetAuthenticatorAsync(user.Id);

            Assert.False((await h.ManageService().VerifyAuthenticatorAsync(user.Id, TotpCode.Compute(oldKey))).Valid);
        }

        // ---------------- RegenerateRecoveryCodesAsync ----------------

        [Fact]
        public async Task RegenerateRecoveryCodes_returns_ten_distinct_codes_when_2fa_is_on()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);

            var codes = await h.ManageService().RegenerateRecoveryCodesAsync(user.Id);

            Assert.Equal(10, codes!.Distinct().Count());
        }

        [Fact]
        public async Task RegenerateRecoveryCodes_with_2fa_off_is_null_and_generates_nothing()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            Assert.Null(await h.ManageService().RegenerateRecoveryCodesAsync(user.Id));
            Assert.Equal(0, await h.Users.CountRecoveryCodesAsync(await h.ReloadAsync(user)));
        }

        [Fact]
        public async Task RegenerateRecoveryCodes_for_an_unknown_user_throws()
        {
            using var h = new IdentityServiceHarness();

            await Assert.ThrowsAsync<InvalidOperationException>(() => h.ManageService().RegenerateRecoveryCodesAsync(Missing));
        }

        [Fact]
        public async Task RegenerateRecoveryCodes_invalidates_the_previous_set()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);
            var service = h.ManageService();
            var old = (await service.RegenerateRecoveryCodesAsync(user.Id))!;

            await service.RegenerateRecoveryCodesAsync(user.Id);

            Assert.False((await h.Users.RedeemTwoFactorRecoveryCodeAsync(await h.ReloadAsync(user), old[0])).Succeeded);
        }

        [Fact]
        public async Task RegenerateRecoveryCodes_after_using_some_restores_the_full_ten()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);
            var service = h.ManageService();
            var first = (await service.RegenerateRecoveryCodesAsync(user.Id))!;
            await h.Users.RedeemTwoFactorRecoveryCodeAsync(await h.ReloadAsync(user), first[0]);

            await service.RegenerateRecoveryCodesAsync(user.Id);

            Assert.Equal(10, await h.Users.CountRecoveryCodesAsync(await h.ReloadAsync(user)));
        }

        // ---------------- ForgetBrowserAsync (no rejection path) ----------------

        [Fact]
        public async Task ForgetBrowser_deletes_the_remember_this_browser_cookie()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.RememberTwoFactorClientAsync(user);

            await h.ManageService().ForgetBrowserAsync();

            Assert.False(h.Jar.Has(IdentityConstants.TwoFactorRememberMeScheme));
        }

        [Fact]
        public async Task ForgetBrowser_without_a_remembered_browser_completes()
        {
            using var h = new IdentityServiceHarness();

            await h.ManageService().ForgetBrowserAsync();

            Assert.Equal(new[] { ("signout", IdentityConstants.TwoFactorRememberMeScheme) }, h.Jar.Log);
        }

        [Fact]
        public async Task ForgetBrowser_keeps_the_application_cookie()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, isPersistent: false);
            await h.SignIn.RememberTwoFactorClientAsync(user);

            await h.ManageService().ForgetBrowserAsync();

            Assert.True(h.Jar.Has(IdentityConstants.ApplicationScheme));
        }

        [Fact]
        public async Task ForgetBrowser_twice_leaves_no_remembered_browser()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.RememberTwoFactorClientAsync(user);
            var service = h.ManageService();

            await service.ForgetBrowserAsync();
            await service.ForgetBrowserAsync();

            Assert.False(h.Jar.Has(IdentityConstants.TwoFactorRememberMeScheme));
        }

        // ---------------- ConfirmEmailChangeAsync ----------------

        private static Task<string> ChangeTokenAsync(IdentityServiceHarness h, MyHubUser user, string newEmail)
            => h.Users.GenerateChangeEmailTokenAsync(user, newEmail);

        [Fact]
        public async Task ConfirmEmailChange_with_a_valid_token_changes_email_and_user_name()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            var token = await ChangeTokenAsync(h, user, "new@example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "new@example.com", token);

            Assert.True(result.Succeeded);
            var reloaded = await h.ReloadAsync(user);
            Assert.Equal("new@example.com", reloaded.Email);
            Assert.Equal("new@example.com", reloaded.UserName);
            Assert.True(reloaded.EmailConfirmed);
            var stored = await h.StoredAsync(user);
            Assert.Equal(("NEW@EXAMPLE.COM", "NEW@EXAMPLE.COM"), (stored.NormalizedEmail, stored.NormalizedUserName));
        }

        [Fact]
        public async Task ConfirmEmailChange_for_an_unknown_user_is_an_invalid_token()
        {
            using var h = new IdentityServiceHarness();

            var result = await h.ManageService().ConfirmEmailChangeAsync(Missing, "new@example.com", "token");

            Assert.Equal("InvalidToken", Assert.Single(result.Errors).Code);
        }

        [Fact]
        public async Task ConfirmEmailChange_with_a_token_for_another_address_fails_and_keeps_the_email()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            var token = await ChangeTokenAsync(h, user, "other@example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "new@example.com", token);

            Assert.False(result.Succeeded);
            Assert.Equal("old@example.com", (await h.ReloadAsync(user)).Email);
        }

        [Fact]
        public async Task ConfirmEmailChange_refreshes_the_cookie_of_a_browser_signed_in_as_that_user()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            await h.SignIn.SignInAsync(user, isPersistent: false);
            var token = await ChangeTokenAsync(h, user, "new@example.com");
            h.Jar.Log.Clear();

            await h.ManageService().ConfirmEmailChangeAsync(user.Id, "new@example.com", token);

            Assert.True(SignedInAgain(h));
        }

        [Fact]
        public async Task ConfirmEmailChange_opened_anonymously_signs_nobody_in()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            var token = await ChangeTokenAsync(h, user, "new@example.com");

            Assert.True((await h.ManageService().ConfirmEmailChangeAsync(user.Id, "new@example.com", token)).Succeeded);

            Assert.False(h.Jar.Has(IdentityConstants.ApplicationScheme));
        }

        [Fact]
        public async Task ConfirmEmailChange_in_a_browser_signed_in_as_someone_else_leaves_that_cookie_alone()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            var other = await h.CreateUserAsync("other@example.com");
            await h.SignIn.SignInAsync(other, isPersistent: false);
            var token = await ChangeTokenAsync(h, user, "new@example.com");
            h.Jar.Log.Clear();

            await h.ManageService().ConfirmEmailChangeAsync(user.Id, "new@example.com", token);

            Assert.Empty(h.Jar.Log);
            Assert.Equal(other.Id, h.Jar.Principal(IdentityConstants.ApplicationScheme)!.FindFirstValue(ClaimTypes.NameIdentifier));
        }

        [Fact]
        public async Task ConfirmEmailChange_to_an_address_that_is_another_accounts_user_name_fails_and_keeps_the_email()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            await h.CreateUserAsync("taken@example.com");
            var token = await ChangeTokenAsync(h, user, "taken@example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "taken@example.com", token);

            Assert.False(result.Succeeded);
            Assert.Equal("old@example.com", (await h.ReloadAsync(user)).Email);
            await AssertUnchangedAsync(h, user, "old@example.com");
        }

        /// <summary>Stored row and tracked entity both keep the old email, user name and confirmation.</summary>
        private static async Task AssertUnchangedAsync(IdentityServiceHarness h, MyHubUser user, string oldAddress)
        {
            foreach (var u in new[] { await h.StoredAsync(user), await h.ReloadAsync(user) })
            {
                Assert.Equal((oldAddress, oldAddress, true), (u.Email, u.UserName, u.EmailConfirmed));
                Assert.Equal((oldAddress.ToUpperInvariant(), oldAddress.ToUpperInvariant()), (u.NormalizedEmail, u.NormalizedUserName));
            }
        }

        private static async Task CreateAccountAsync(IdentityServiceHarness h, string userName, string email)
            => Assert.True((await h.Users.CreateAsync(new MyHubUser { UserName = userName, Email = email, StripeCustomerId = "" })).Succeeded);

        [Fact]
        public async Task ConfirmEmailChange_to_another_accounts_email_under_a_different_user_name_is_a_duplicate_email()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            await CreateAccountAsync(h, userName: "someone-else", email: "taken@example.com");
            var token = await ChangeTokenAsync(h, user, "taken@example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "taken@example.com", token);

            Assert.Equal("DuplicateEmail", Assert.Single(result.Errors).Code);
            await AssertUnchangedAsync(h, user, "old@example.com");
        }

        [Fact]
        public async Task ConfirmEmailChange_to_another_accounts_user_name_only_is_a_duplicate_user_name_and_stores_neither_value()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            await CreateAccountAsync(h, userName: "taken@example.com", email: "someone@example.com");
            var token = await ChangeTokenAsync(h, user, "taken@example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "taken@example.com", token);

            Assert.Equal("DuplicateUserName", Assert.Single(result.Errors).Code);
            await AssertUnchangedAsync(h, user, "old@example.com");
        }

        [Fact]
        public async Task ConfirmEmailChange_to_another_accounts_address_in_other_letter_case_is_refused()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            await h.CreateUserAsync("taken@example.com");
            var token = await ChangeTokenAsync(h, user, "TAKEN@Example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "TAKEN@Example.com", token);

            Assert.False(result.Succeeded);
            await AssertUnchangedAsync(h, user, "old@example.com");
        }

        [Fact]
        public async Task ConfirmEmailChange_to_an_address_not_allowed_as_a_user_name_stores_neither_value()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            var token = await ChangeTokenAsync(h, user, "jürgen@example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "jürgen@example.com", token);

            Assert.Equal("InvalidUserName", Assert.Single(result.Errors).Code);
            await AssertUnchangedAsync(h, user, "old@example.com");
        }

        [Fact]
        public async Task ConfirmEmailChange_with_a_wrong_token_leaves_email_and_user_name_unchanged()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "new@example.com", "not-a-token");

            Assert.Equal("InvalidToken", Assert.Single(result.Errors).Code);
            await AssertUnchangedAsync(h, user, "old@example.com");
        }

        [Fact]
        public async Task ConfirmEmailChange_of_only_the_letter_case_of_the_own_address_succeeds()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("old@example.com");
            var token = await ChangeTokenAsync(h, user, "Old@Example.com");

            var result = await h.ManageService().ConfirmEmailChangeAsync(user.Id, "Old@Example.com", token);

            Assert.True(result.Succeeded);
            var stored = await h.StoredAsync(user);
            Assert.Equal(("Old@Example.com", "Old@Example.com"), (stored.Email, stored.UserName));
        }

        // ---------------- FormatKey (no rejection path) ----------------

        [Fact]
        public void FormatKey_groups_by_four_in_lower_case()
            => Assert.Equal("abcd efgh ijkl", AccountManageService.FormatKey("ABCDEFGHIJKL"));

        [Fact]
        public void FormatKey_of_exactly_four_characters_has_no_trailing_space()
            => Assert.Equal("abcd", AccountManageService.FormatKey("ABCD"));

        [Fact]
        public void FormatKey_puts_a_short_remainder_in_its_own_group()
            => Assert.Equal("abcd e", AccountManageService.FormatKey("ABCDE"));

        [Fact]
        public void FormatKey_of_an_empty_key_is_empty()
            => Assert.Equal(string.Empty, AccountManageService.FormatKey(string.Empty));

        // ---------------- AuthenticatorUri (no rejection path) ----------------

        [Fact]
        public void AuthenticatorUri_is_the_otpauth_totp_uri_with_six_digits()
            => Assert.Equal("otpauth://totp/MyHub:a@b.pl?secret=KEY234&issuer=MyHub&digits=6",
                AccountManageService.AuthenticatorUri("MyHub", "a@b.pl", "KEY234"));

        [Fact]
        public void AuthenticatorUri_encodes_spaces_and_ampersands_in_the_issuer_and_keeps_the_at_sign()
            => Assert.Equal("otpauth://totp/A%20%26%20B:a@b.pl?secret=K&issuer=A%20%26%20B&digits=6",
                AccountManageService.AuthenticatorUri("A & B", "a@b.pl", "K"));

        [Fact]
        public void AuthenticatorUri_encodes_a_unicode_email()
            => Assert.Contains(":%C5%BC@b.pl?", AccountManageService.AuthenticatorUri("MyHub", "ż@b.pl", "K"));

        [Fact]
        public void AuthenticatorUri_with_an_empty_email_keeps_the_label_separator()
            => Assert.Equal("otpauth://totp/MyHub:?secret=K&issuer=MyHub&digits=6", AccountManageService.AuthenticatorUri("MyHub", "", "K"));
    }
}
