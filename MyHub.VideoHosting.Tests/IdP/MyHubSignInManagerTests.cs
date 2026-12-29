using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    /// <summary>
    /// MyHubSignInManager over the real Identity stack (<see cref="IdentityServiceHarness"/>). The external-login
    /// functions are in <see cref="MyHubSignInManagerExternalLoginTests"/>.
    /// </summary>
    public class MyHubSignInManagerTests
    {
        private static readonly string AppScheme = IdentityConstants.ApplicationScheme;
        private static readonly string PartialScheme = IdentityConstants.TwoFactorUserIdScheme;
        private static readonly string RememberScheme = IdentityConstants.TwoFactorRememberMeScheme;

        private static MyHubSignInManager Sut(IdentityServiceHarness h) => new(h.SignIn, h.Users);

        private static MyHubUserDto Dto(MyHubUser user) => Dto(Guid.Parse(user.Id), user.Email!);

        private static MyHubUserDto Dto(Guid id, string email = "nobody@example.com")
            => new(id, email, "", true, "", DateTime.MinValue, DateTime.MinValue, null);

        private static string? SignedInUserId(IdentityServiceHarness h)
            => h.Jar.Principal(AppScheme)?.FindFirstValue(ClaimTypes.NameIdentifier);

        private static async Task<AuthenticationProperties> AppCookieProperties(IdentityServiceHarness h)
            => (await h.Http.AuthenticateAsync(AppScheme)).Properties!;

        private static ClaimsPrincipal PrincipalOf(string? authenticationType)
            => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "user-1") }, authenticationType));

        /// <summary>A user with 2FA on who has passed the password step; returns the user and the authenticator key.</summary>
        private static async Task<(MyHubUser User, string Key)> PasswordStepAsync(IdentityServiceHarness h, bool isPersistent = false)
        {
            var user = await h.CreateUserAsync();
            var key = await h.EnableAuthenticatorAsync(user);
            Assert.True((await h.SignIn.PasswordSignInAsync(user.Email!, IdentityServiceHarness.Password, isPersistent, true)).RequiresTwoFactor);
            return (user, key);
        }

        // ---------------- ForgetTwoFactorClientAsync (no rejection path) ----------------

        [Fact]
        public async Task ForgetTwoFactorClient_removes_the_remembered_browser()
        {
            using var h = new IdentityServiceHarness();
            await h.SignIn.RememberTwoFactorClientAsync(await h.CreateUserAsync());
            Assert.True(h.Jar.Has(RememberScheme));

            await Sut(h).ForgetTwoFactorClientAsync();

            Assert.False(h.Jar.Has(RememberScheme));
        }

        [Fact]
        public async Task ForgetTwoFactorClient_keeps_the_current_session()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, false);
            await h.SignIn.RememberTwoFactorClientAsync(user);

            await Sut(h).ForgetTwoFactorClientAsync();

            Assert.False(h.Jar.Has(RememberScheme));
            Assert.Equal(user.Id, SignedInUserId(h));
        }

        [Fact]
        public async Task ForgetTwoFactorClient_with_nothing_remembered_leaves_nothing_remembered()
        {
            using var h = new IdentityServiceHarness();

            await Sut(h).ForgetTwoFactorClientAsync();

            Assert.False(h.Jar.Has(RememberScheme));
            Assert.Equal(new[] { ("signout", RememberScheme) }, h.Jar.Log);
        }

        [Fact]
        public async Task ForgetTwoFactorClient_makes_the_next_password_sign_in_ask_for_a_code_again()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);
            await h.SignIn.RememberTwoFactorClientAsync(user);
            Assert.True((await h.SignIn.PasswordSignInAsync(user.Email!, IdentityServiceHarness.Password, false, true)).Succeeded);

            await Sut(h).ForgetTwoFactorClientAsync();

            Assert.True((await h.SignIn.PasswordSignInAsync(user.Email!, IdentityServiceHarness.Password, false, true)).RequiresTwoFactor);
        }

        // ---------------- GetExternalAuthenticationSchemesAsync (no rejection path) ----------------

        private static void AddScheme(IdentityServiceHarness h, string name, string? displayName)
            => h.Provider.GetRequiredService<IAuthenticationSchemeProvider>()
                .AddScheme(new AuthenticationScheme(name, displayName, typeof(CookieAuthenticationHandler)));

        [Fact]
        public async Task GetExternalAuthenticationSchemes_returns_a_provider_with_its_display_name()
        {
            using var h = new IdentityServiceHarness();
            AddScheme(h, "google", "Google");

            var scheme = Assert.Single(await Sut(h).GetExternalAuthenticationSchemesAsync());

            Assert.Equal("google", scheme.Name);
            Assert.Equal("Google", scheme.DisplayName);
        }

        [Fact]
        public async Task GetExternalAuthenticationSchemes_without_external_providers_is_empty_and_hides_the_identity_cookies()
        {
            using var h = new IdentityServiceHarness();

            Assert.Empty(await Sut(h).GetExternalAuthenticationSchemesAsync());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task GetExternalAuthenticationSchemes_leaves_out_a_scheme_without_a_display_name(string? displayName)
        {
            using var h = new IdentityServiceHarness();
            AddScheme(h, "internal", displayName);
            AddScheme(h, "google", "Google");

            Assert.Equal(new[] { "google" }, (await Sut(h).GetExternalAuthenticationSchemesAsync()).Select(s => s.Name));
        }

        [Fact]
        public async Task GetExternalAuthenticationSchemes_returns_every_provider()
        {
            using var h = new IdentityServiceHarness();
            AddScheme(h, "google", "Google");
            AddScheme(h, "apple", "Apple");

            Assert.Equal(new[] { "apple", "google" },
                (await Sut(h).GetExternalAuthenticationSchemesAsync()).Select(s => s.Name).Order());
        }

        // ---------------- GetTwoFactorAuthenticationUserAsync ----------------

        private static void SetPartialCookie(IdentityServiceHarness h, string userId)
            => h.Jar.Set(PartialScheme, new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, userId) }, PartialScheme)));

        [Fact]
        public async Task GetTwoFactorAuthenticationUser_maps_the_user_of_the_partial_sign_in()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            user.StripeCustomerId = "cus_1";
            user.SubscriptionStartDateUTC = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
            user.SubscriptionEndDateUTC = new DateTime(2026, 2, 3, 0, 0, 0, DateTimeKind.Utc);
            user.HangfireJobId = "job-7";
            await h.Users.UpdateAsync(user);
            SetPartialCookie(h, user.Id);

            var dto = await Sut(h).GetTwoFactorAuthenticationUserAsync();

            Assert.NotNull(dto);
            Assert.Equal(Guid.Parse(user.Id), dto!.Id);
            Assert.Equal("viewer@example.com", dto.UserEmail);
            Assert.True(dto.IsActive);
            Assert.Equal("cus_1", dto.StripeCustomerId);
            Assert.Equal(user.SubscriptionStartDateUTC, dto.SubscriptionStartDateUTC);
            Assert.Equal(user.SubscriptionEndDateUTC, dto.SubscriptionEndDateUTC);
            Assert.Equal("job-7", dto.HangfireJobId);
        }

        [Fact]
        public async Task GetTwoFactorAuthenticationUser_without_a_partial_sign_in_is_null()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync();

            Assert.Null(await Sut(h).GetTwoFactorAuthenticationUserAsync());
        }

        [Fact]
        public async Task GetTwoFactorAuthenticationUser_ignores_a_full_session()
        {
            using var h = new IdentityServiceHarness();
            await h.SignIn.SignInAsync(await h.CreateUserAsync(), false);

            Assert.Null(await Sut(h).GetTwoFactorAuthenticationUserAsync());
        }

        [Fact]
        public async Task GetTwoFactorAuthenticationUser_is_null_when_the_account_was_deleted_after_the_password_step()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            SetPartialCookie(h, user.Id);
            await h.Users.DeleteAsync(user);

            Assert.Null(await Sut(h).GetTwoFactorAuthenticationUserAsync());
        }

        [Fact]
        public async Task GetTwoFactorAuthenticationUser_of_an_unconfirmed_account_without_a_subscription_is_inactive_with_empty_dates()
        {
            using var h = new IdentityServiceHarness();
            SetPartialCookie(h, (await h.CreateUserAsync(confirmed: false)).Id);

            var dto = await Sut(h).GetTwoFactorAuthenticationUserAsync();

            Assert.False(dto!.IsActive);
            Assert.Equal(DateTime.MinValue, dto.SubscriptionStartDateUTC);
            Assert.Equal(DateTime.MinValue, dto.SubscriptionEndDateUTC);
            Assert.Null(dto.HangfireJobId);
        }

        // ---------------- PasswordSignInAsync ----------------

        [Fact]
        public async Task PasswordSignIn_with_the_right_password_starts_a_session()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            var result = await Sut(h).PasswordSignInAsync(user.Email!, IdentityServiceHarness.Password, false, true);

            Assert.True(result.Succeeded);
            Assert.Equal(user.Id, SignedInUserId(h));
        }

        [Theory]
        [InlineData("viewer@example.com", "Wrong!Passw0rd")]
        [InlineData("nobody@example.com", IdentityServiceHarness.Password)]
        public async Task PasswordSignIn_with_a_wrong_password_or_an_unknown_user_fails_without_a_session(string userName, string password)
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync();

            var result = await Sut(h).PasswordSignInAsync(userName, password, false, true);

            Assert.Same(SignInResult.Failed, result);
            Assert.False(h.Jar.Has(AppScheme));
        }

        [Fact]
        public async Task PasswordSignIn_of_an_unconfirmed_account_is_not_allowed()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(confirmed: false);

            var result = await Sut(h).PasswordSignInAsync(user.Email!, IdentityServiceHarness.Password, false, true);

            Assert.True(result.IsNotAllowed);
            Assert.False(h.Jar.Has(AppScheme));
        }

        [Fact]
        public async Task PasswordSignIn_with_2fa_on_stops_at_the_partial_sign_in()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);

            var result = await Sut(h).PasswordSignInAsync(user.Email!, IdentityServiceHarness.Password, false, true);

            Assert.True(result.RequiresTwoFactor);
            Assert.True(h.Jar.Has(PartialScheme));
            Assert.False(h.Jar.Has(AppScheme));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PasswordSignIn_locks_out_at_the_limit_only_when_failures_count(bool lockoutOnFailure)
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            SignInResult last = SignInResult.Success;
            for (var i = 0; i < IdentityServiceHarness.MaxFailedAttempts; i++)
                last = await Sut(h).PasswordSignInAsync(user.Email!, "Wrong!Passw0rd", false, lockoutOnFailure);

            Assert.Equal(lockoutOnFailure, last.IsLockedOut);
            Assert.Equal(lockoutOnFailure, await h.Users.IsLockedOutAsync(user));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task PasswordSignIn_passes_on_whether_the_session_is_persistent(bool isPersistent)
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await Sut(h).PasswordSignInAsync(user.Email!, IdentityServiceHarness.Password, isPersistent, true);

            Assert.Equal(isPersistent, (await AppCookieProperties(h)).IsPersistent);
        }

        // ---------------- RefreshSignInAsync ----------------

        [Fact]
        public async Task RefreshSignIn_reissues_the_session_with_the_current_security_stamp()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, false);
            await h.Users.UpdateSecurityStampAsync(user);
            var stampClaim = h.Users.Options.ClaimsIdentity.SecurityStampClaimType;
            Assert.NotEqual(user.SecurityStamp, h.Jar.Principal(AppScheme)!.FindFirstValue(stampClaim));

            await Sut(h).RefreshSignInAsync(Dto(user));

            Assert.Equal(user.SecurityStamp, h.Jar.Principal(AppScheme)!.FindFirstValue(stampClaim));
        }

        [Fact]
        public async Task RefreshSignIn_for_another_user_keeps_the_existing_session()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var other = await h.CreateUserAsync("other@example.com");
            await h.SignIn.SignInAsync(user, false);

            await Sut(h).RefreshSignInAsync(Dto(other));

            Assert.Equal(user.Id, SignedInUserId(h));
        }

        [Fact]
        public async Task RefreshSignIn_for_an_unknown_user_issues_nothing()
        {
            using var h = new IdentityServiceHarness();
            await h.SignIn.SignInAsync(await h.CreateUserAsync(), false);
            h.Jar.Log.Clear();

            await Sut(h).RefreshSignInAsync(Dto(Guid.NewGuid()));

            Assert.Empty(h.Jar.Log);
        }

        [Fact]
        public async Task RefreshSignIn_without_a_session_does_not_create_one()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await Sut(h).RefreshSignInAsync(Dto(user));

            Assert.False(h.Jar.Has(AppScheme));
        }

        [Fact]
        public async Task RefreshSignIn_keeps_persistence_and_authentication_method()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, true, "TestProvider");
            h.Jar.Log.Clear();

            await Sut(h).RefreshSignInAsync(Dto(user));

            Assert.Equal(new[] { ("signin", AppScheme) }, h.Jar.Log);
            Assert.True((await AppCookieProperties(h)).IsPersistent);
            Assert.Equal("TestProvider", h.Jar.Principal(AppScheme)!.FindFirstValue(ClaimTypes.AuthenticationMethod));
        }

        // ---------------- SignInAsync ----------------

        [Fact]
        public async Task SignIn_starts_a_session_for_the_user()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await Sut(h).SignInAsync(Dto(user), false);

            Assert.Equal(user.Id, SignedInUserId(h));
            Assert.False((await AppCookieProperties(h)).IsPersistent);
        }

        [Fact]
        public async Task SignIn_of_an_unknown_user_starts_no_session()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync();

            await Sut(h).SignInAsync(Dto(Guid.NewGuid(), "viewer@example.com"), false);

            Assert.False(h.Jar.Has(AppScheme));
        }

        [Fact]
        public async Task SignIn_can_be_persistent_and_carry_the_authentication_method()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await Sut(h).SignInAsync(Dto(user), true, "TestProvider");

            Assert.True((await AppCookieProperties(h)).IsPersistent);
            Assert.Equal("TestProvider", h.Jar.Principal(AppScheme)!.FindFirstValue(ClaimTypes.AuthenticationMethod));
        }

        [Fact]
        public async Task SignIn_takes_the_email_from_the_stored_account_not_from_the_dto()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await Sut(h).SignInAsync(Dto(Guid.Parse(user.Id), "stale@example.com"), false);

            Assert.Equal("viewer@example.com", h.Jar.Principal(AppScheme)!.FindFirstValue(ClaimTypes.Email));
        }

        // ---------------- SignOutAsync (no rejection path) ----------------

        [Fact]
        public async Task SignOut_ends_the_session()
        {
            using var h = new IdentityServiceHarness();
            await h.SignIn.SignInAsync(await h.CreateUserAsync(), false);

            await Sut(h).SignOutAsync();

            Assert.False(h.Jar.Has(AppScheme));
        }

        [Fact]
        public async Task SignOut_also_drops_a_partial_two_factor_sign_in()
        {
            using var h = new IdentityServiceHarness();
            await PasswordStepAsync(h);

            await Sut(h).SignOutAsync();

            Assert.False(h.Jar.Has(PartialScheme));
        }

        [Fact]
        public async Task SignOut_keeps_the_browser_remembered_for_2fa()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, false);
            await h.SignIn.RememberTwoFactorClientAsync(user);

            await Sut(h).SignOutAsync();

            Assert.False(h.Jar.Has(AppScheme));
            Assert.True(h.Jar.Has(RememberScheme));
        }

        [Fact]
        public async Task SignOut_without_a_session_still_clears_the_application_cookie()
        {
            using var h = new IdentityServiceHarness();

            await Sut(h).SignOutAsync();

            Assert.Contains(("signout", AppScheme), h.Jar.Log);
            Assert.DoesNotContain(h.Jar.Log, l => l.Action == "signin");
        }

        // ---------------- TwoFactorAuthenticatorSignInAsync ----------------

        [Fact]
        public async Task TwoFactorAuthenticatorSignIn_with_the_current_code_starts_a_session()
        {
            using var h = new IdentityServiceHarness();
            var (user, key) = await PasswordStepAsync(h);

            var result = await Sut(h).TwoFactorAuthenticatorSignInAsync(TotpCode.Compute(key), false, false);

            Assert.True(result.Succeeded);
            Assert.Equal(user.Id, SignedInUserId(h));
            Assert.False(h.Jar.Has(PartialScheme));
            Assert.False(h.Jar.Has(RememberScheme));
        }

        [Fact]
        public async Task TwoFactorAuthenticatorSignIn_with_a_wrong_code_fails_without_a_session()
        {
            using var h = new IdentityServiceHarness();
            var (_, key) = await PasswordStepAsync(h);

            var result = await Sut(h).TwoFactorAuthenticatorSignInAsync(TotpCode.Wrong(key), false, false);

            Assert.Same(SignInResult.Failed, result);
            Assert.False(h.Jar.Has(AppScheme));
        }

        [Fact]
        public async Task TwoFactorAuthenticatorSignIn_without_the_password_step_fails_even_with_a_valid_code()
        {
            using var h = new IdentityServiceHarness();
            var key = await h.EnableAuthenticatorAsync(await h.CreateUserAsync());

            var result = await Sut(h).TwoFactorAuthenticatorSignInAsync(TotpCode.Compute(key), false, false);

            Assert.Same(SignInResult.Failed, result);
            Assert.False(h.Jar.Has(AppScheme));
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task TwoFactorAuthenticatorSignIn_keeps_persistence_and_remembering_the_browser_apart(bool isPersistent, bool rememberClient)
        {
            using var h = new IdentityServiceHarness();
            var (_, key) = await PasswordStepAsync(h);

            await Sut(h).TwoFactorAuthenticatorSignInAsync(TotpCode.Compute(key), isPersistent, rememberClient);

            Assert.Equal(isPersistent, (await AppCookieProperties(h)).IsPersistent);
            Assert.Equal(rememberClient, h.Jar.Has(RememberScheme));
        }

        [Fact]
        public async Task TwoFactorAuthenticatorSignIn_locks_out_at_the_limit_and_then_refuses_the_right_code()
        {
            using var h = new IdentityServiceHarness();
            var (_, key) = await PasswordStepAsync(h);
            for (var i = 0; i < IdentityServiceHarness.MaxFailedAttempts; i++)
                await Sut(h).TwoFactorAuthenticatorSignInAsync(TotpCode.Wrong(key), false, false);

            var result = await Sut(h).TwoFactorAuthenticatorSignInAsync(TotpCode.Compute(key), false, false);

            Assert.True(result.IsLockedOut);
            Assert.False(h.Jar.Has(AppScheme));
        }

        // ---------------- TwoFactorRecoveryCodeSignInAsync ----------------

        private static async Task<string[]> RecoveryCodesAsync(IdentityServiceHarness h, MyHubUser user, int count)
            => (await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, count))!.ToArray();

        [Fact]
        public async Task TwoFactorRecoveryCodeSignIn_with_an_unused_code_starts_a_session()
        {
            using var h = new IdentityServiceHarness();
            var (user, _) = await PasswordStepAsync(h);
            var codes = await RecoveryCodesAsync(h, user, 2);

            var result = await Sut(h).TwoFactorRecoveryCodeSignInAsync(codes[0]);

            Assert.True(result.Succeeded);
            Assert.Equal(user.Id, SignedInUserId(h));
        }

        [Fact]
        public async Task TwoFactorRecoveryCodeSignIn_with_an_unknown_code_fails_and_uses_up_nothing()
        {
            using var h = new IdentityServiceHarness();
            var (user, _) = await PasswordStepAsync(h);
            await RecoveryCodesAsync(h, user, 2);

            var result = await Sut(h).TwoFactorRecoveryCodeSignInAsync("not-a-code");

            Assert.Same(SignInResult.Failed, result);
            Assert.False(h.Jar.Has(AppScheme));
            Assert.Equal(2, await h.Users.CountRecoveryCodesAsync(user));
        }

        [Fact]
        public async Task TwoFactorRecoveryCodeSignIn_without_the_password_step_fails_and_keeps_the_code()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.EnableAuthenticatorAsync(user);
            var codes = await RecoveryCodesAsync(h, user, 1);

            var result = await Sut(h).TwoFactorRecoveryCodeSignInAsync(codes[0]);

            Assert.Same(SignInResult.Failed, result);
            Assert.Equal(1, await h.Users.CountRecoveryCodesAsync(user));
        }

        [Fact]
        public async Task TwoFactorRecoveryCodeSignIn_accepts_the_last_code_once_only()
        {
            using var h = new IdentityServiceHarness();
            var (user, _) = await PasswordStepAsync(h);
            var code = (await RecoveryCodesAsync(h, user, 1))[0];

            Assert.True((await Sut(h).TwoFactorRecoveryCodeSignInAsync(code)).Succeeded);

            Assert.Equal(0, await h.Users.CountRecoveryCodesAsync(user));
            Assert.Same(SignInResult.Failed, await Sut(h).TwoFactorRecoveryCodeSignInAsync(code));
        }

        [Fact]
        public async Task TwoFactorRecoveryCodeSignIn_neither_persists_the_session_nor_remembers_the_browser()
        {
            using var h = new IdentityServiceHarness();
            var (user, _) = await PasswordStepAsync(h, isPersistent: true);
            var codes = await RecoveryCodesAsync(h, user, 1);

            await Sut(h).TwoFactorRecoveryCodeSignInAsync(codes[0]);

            Assert.False((await AppCookieProperties(h)).IsPersistent);
            Assert.False(h.Jar.Has(RememberScheme));
        }

        // ---------------- IsTwoFactorClientRememberedAsync ----------------

        [Fact]
        public async Task IsTwoFactorClientRemembered_is_true_for_the_remembered_user()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.RememberTwoFactorClientAsync(user);

            Assert.True(await Sut(h).IsTwoFactorClientRememberedAsync(Dto(user)));
        }

        [Fact]
        public async Task IsTwoFactorClientRemembered_refuses_a_browser_remembered_for_another_user()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.RememberTwoFactorClientAsync(await h.CreateUserAsync("other@example.com"));

            Assert.False(await Sut(h).IsTwoFactorClientRememberedAsync(Dto(user)));
        }

        [Fact]
        public async Task IsTwoFactorClientRemembered_is_false_with_only_a_full_session()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.SignInAsync(user, true);

            Assert.False(await Sut(h).IsTwoFactorClientRememberedAsync(Dto(user)));
        }

        [Fact]
        public async Task IsTwoFactorClientRemembered_goes_by_the_id_when_the_dto_email_is_stale()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.SignIn.RememberTwoFactorClientAsync(user);

            Assert.True(await Sut(h).IsTwoFactorClientRememberedAsync(Dto(Guid.Parse(user.Id), "stale@example.com")));
        }

        // ---------------- IsSignedIn ----------------

        [Fact]
        public void IsSignedIn_is_true_for_an_application_principal()
        {
            using var h = new IdentityServiceHarness();

            Assert.True(Sut(h).IsSignedIn(PrincipalOf(AppScheme)));
        }

        [Fact]
        public void IsSignedIn_refuses_an_anonymous_principal()
        {
            using var h = new IdentityServiceHarness();

            Assert.False(Sut(h).IsSignedIn(new ClaimsPrincipal(new ClaimsIdentity())));
        }

        [Fact]
        public void IsSignedIn_refuses_a_partial_two_factor_principal()
        {
            using var h = new IdentityServiceHarness();

            Assert.False(Sut(h).IsSignedIn(PrincipalOf(PartialScheme)));
        }

        [Fact]
        public void IsSignedIn_is_false_for_a_principal_without_identities()
        {
            using var h = new IdentityServiceHarness();

            Assert.False(Sut(h).IsSignedIn(new ClaimsPrincipal()));
        }

        [Fact]
        public void IsSignedIn_finds_the_application_identity_behind_another_one()
        {
            using var h = new IdentityServiceHarness();
            var principal = PrincipalOf("Bearer");
            principal.AddIdentity(new ClaimsIdentity(AppScheme));

            Assert.True(Sut(h).IsSignedIn(principal));
        }
    }
}
