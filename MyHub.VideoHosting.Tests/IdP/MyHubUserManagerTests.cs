using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    /// <summary>MyHubUserManager over the real Identity stack (<see cref="IdentityServiceHarness"/>).</summary>
    public class MyHubUserManagerTests
    {
        private const string NewPassword = "Another!Passw0rd";

        private static MyHubUserManager Sut(IdentityServiceHarness h) => new(h.Users);

        private static MyHubUserDto Dto(MyHubUser user) => Dto(Guid.Parse(user.Id), user.Email!);

        private static MyHubUserDto Dto(Guid id, string email, string role = "", bool isActive = false)
            => new(id, email, role, isActive, "", DateTime.MinValue, DateTime.MinValue, null);

        private static string[] Codes(IdentityResult result) => result.Errors.Select(e => e.Code).ToArray();

        private static Task<int> UserCountAsync(IdentityServiceHarness h)
            => h.Provider.GetRequiredService<AppDbContext>().Users.CountAsync();

        private static async Task CreateRolesAsync(IdentityServiceHarness h, params string[] names)
        {
            var roles = h.Provider.GetRequiredService<RoleManager<IdentityRole>>();
            foreach (var name in names) Assert.True((await roles.CreateAsync(new IdentityRole(name))).Succeeded);
        }

        // ---------------- AddToRoleAsync ----------------

        [Fact]
        public async Task AddToRole_gives_the_user_the_role()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await CreateRolesAsync(h, RoleNames.Subscriber);

            var result = await Sut(h).AddToRoleAsync(Dto(user), RoleNames.Subscriber);

            Assert.True(result.Succeeded);
            Assert.Equal(new[] { RoleNames.Subscriber }, await h.Users.GetRolesAsync(user));
        }

        [Fact]
        public async Task AddToRole_with_a_role_that_does_not_exist_is_refused()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(() => Sut(h).AddToRoleAsync(Dto(user), "NoSuchRole"));

            Assert.Empty(await h.Users.GetRolesAsync(user));
        }

        [Fact]
        public async Task AddToRole_twice_fails_the_second_time_and_keeps_one_membership()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await CreateRolesAsync(h, RoleNames.Subscriber);
            await Sut(h).AddToRoleAsync(Dto(user), RoleNames.Subscriber);

            var result = await Sut(h).AddToRoleAsync(Dto(user), RoleNames.Subscriber);

            Assert.Equal(new[] { "UserAlreadyInRole" }, Codes(result));
            Assert.Equal(new[] { RoleNames.Subscriber }, await h.Users.GetRolesAsync(user));
        }

        [Fact]
        public async Task AddToRole_finds_the_user_by_email_in_any_case_whatever_the_dto_id()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await CreateRolesAsync(h, RoleNames.Subscriber);

            var result = await Sut(h).AddToRoleAsync(Dto(Guid.Empty, "VIEWER@Example.COM"), RoleNames.Subscriber);

            Assert.True(result.Succeeded);
            Assert.True(await h.Users.IsInRoleAsync(user, RoleNames.Subscriber));
        }

        [Fact]
        public async Task AddToRole_keeps_the_roles_the_user_already_has()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(admin: true);
            await CreateRolesAsync(h, RoleNames.Creator);

            await Sut(h).AddToRoleAsync(Dto(user), RoleNames.Creator);

            Assert.Equal(new[] { RoleNames.Admin, RoleNames.Creator }.Order(), (await h.Users.GetRolesAsync(user)).Order());
        }

        // ---------------- ChangeEmailAsync ----------------

        [Fact]
        public async Task ChangeEmail_with_a_valid_token_stores_the_new_address()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var token = await h.Users.GenerateChangeEmailTokenAsync(user, "new@example.com");

            var result = await Sut(h).ChangeEmailAsync(Dto(user), "new@example.com", token);

            Assert.True(result.Succeeded);
            Assert.Equal("new@example.com", (await h.StoredAsync(user)).Email);
        }

        [Theory]
        [InlineData("new@example.com", "attacker@example.com")]
        [InlineData("new@example.com", "viewer@example.com")]
        public async Task ChangeEmail_with_a_token_issued_for_another_address_is_refused(string tokenFor, string requested)
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var token = await h.Users.GenerateChangeEmailTokenAsync(user, tokenFor);

            var result = await Sut(h).ChangeEmailAsync(Dto(user), requested, token);

            Assert.Equal(new[] { "InvalidToken" }, Codes(result));
            Assert.Equal("viewer@example.com", (await h.StoredAsync(user)).Email);
        }

        [Fact]
        public async Task ChangeEmail_with_a_token_of_another_user_is_refused()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var token = await h.Users.GenerateChangeEmailTokenAsync(await h.CreateUserAsync("other@example.com"), "new@example.com");

            var result = await Sut(h).ChangeEmailAsync(Dto(user), "new@example.com", token);

            Assert.Equal(new[] { "InvalidToken" }, Codes(result));
            Assert.Equal("viewer@example.com", (await h.StoredAsync(user)).Email);
        }

        [Fact]
        public async Task ChangeEmail_token_works_only_once()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var token = await h.Users.GenerateChangeEmailTokenAsync(user, "new@example.com");
            Assert.True((await Sut(h).ChangeEmailAsync(Dto(user), "new@example.com", token)).Succeeded);

            var second = await Sut(h).ChangeEmailAsync(Dto(user), "new@example.com", token);

            Assert.Equal(new[] { "InvalidToken" }, Codes(second));
        }

        [Fact]
        public async Task ChangeEmail_confirms_an_account_that_was_unconfirmed()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(confirmed: false);
            var token = await h.Users.GenerateChangeEmailTokenAsync(user, "new@example.com");

            await Sut(h).ChangeEmailAsync(Dto(user), "new@example.com", token);

            Assert.True((await h.StoredAsync(user)).EmailConfirmed);
        }

        // ---------------- ChangePasswordAsync ----------------

        [Fact]
        public async Task ChangePassword_replaces_the_password()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            var result = await Sut(h).ChangePasswordAsync(Dto(user), IdentityServiceHarness.Password, NewPassword);

            Assert.True(result.Succeeded);
            Assert.True(await h.Users.CheckPasswordAsync(user, NewPassword));
            Assert.False(await h.Users.CheckPasswordAsync(user, IdentityServiceHarness.Password));
        }

        [Theory]
        [InlineData("Wrong!Passw0rd", NewPassword, "PasswordMismatch")]
        [InlineData(IdentityServiceHarness.Password, "aA1!a", "PasswordTooShort")]
        public async Task ChangePassword_with_a_wrong_current_or_a_weak_new_password_keeps_the_old_one(string current, string next, string code)
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            var result = await Sut(h).ChangePasswordAsync(Dto(user), current, next);

            Assert.Equal(new[] { code }, Codes(result));
            Assert.True(await h.Users.CheckPasswordAsync(user, IdentityServiceHarness.Password));
        }

        [Fact]
        public async Task ChangePassword_of_an_account_without_a_password_is_a_mismatch()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(password: null);

            var result = await Sut(h).ChangePasswordAsync(Dto(user), "", NewPassword);

            Assert.Equal(new[] { "PasswordMismatch" }, Codes(result));
            Assert.False(await h.Users.HasPasswordAsync(user));
        }

        [Fact]
        public async Task ChangePassword_rotates_the_security_stamp()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var before = (await h.StoredAsync(user)).SecurityStamp;

            await Sut(h).ChangePasswordAsync(Dto(user), IdentityServiceHarness.Password, NewPassword);

            Assert.NotEqual(before, (await h.StoredAsync(user)).SecurityStamp);
        }

        [Fact]
        public async Task ChangePassword_accepts_a_unicode_password()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            var result = await Sut(h).ChangePasswordAsync(Dto(user), IdentityServiceHarness.Password, "Zażółć1 gęślą🔑");

            Assert.True(result.Succeeded);
            Assert.True(await h.Users.CheckPasswordAsync(user, "Zażółć1 gęślą🔑"));
        }

        // ---------------- CheckPasswordAsync ----------------

        [Fact]
        public async Task CheckPassword_is_true_for_the_right_password()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            Assert.True(await Sut(h).CheckPasswordAsync(Dto(user), IdentityServiceHarness.Password));
        }

        [Theory]
        [InlineData("Wrong!Passw0rd")]
        [InlineData("harness!passw0rd")] // case matters
        [InlineData("")]
        public async Task CheckPassword_refuses_any_other_password(string password)
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            Assert.False(await Sut(h).CheckPasswordAsync(Dto(user), password));
        }

        [Fact]
        public async Task CheckPassword_for_an_unknown_user_is_false()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync();

            Assert.False(await Sut(h).CheckPasswordAsync(Dto(Guid.NewGuid(), "viewer@example.com"), IdentityServiceHarness.Password));
        }

        [Fact]
        public async Task CheckPassword_of_an_account_without_a_password_is_false()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(password: null);

            Assert.False(await Sut(h).CheckPasswordAsync(Dto(user), ""));
        }

        [Fact]
        public async Task CheckPassword_does_not_count_failures_towards_the_lockout()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            for (var i = 0; i < IdentityServiceHarness.MaxFailedAttempts; i++)
                await Sut(h).CheckPasswordAsync(Dto(user), "Wrong!Passw0rd");

            Assert.Equal(0, (await h.StoredAsync(user)).AccessFailedCount);
            Assert.False(await h.Users.IsLockedOutAsync(user));
        }

        // ---------------- ValidatePasswordAsync ----------------

        [Fact]
        public async Task ValidatePassword_accepts_a_strong_password_and_stores_no_user()
        {
            using var h = new IdentityServiceHarness();

            var result = await Sut(h).ValidatePasswordAsync("new@example.com", NewPassword);

            Assert.True(result.Succeeded);
            Assert.Equal(0, await UserCountAsync(h));
        }

        [Fact]
        public async Task ValidatePassword_reports_every_broken_rule_at_once()
        {
            using var h = new IdentityServiceHarness();

            var result = await Sut(h).ValidatePasswordAsync("new@example.com", "abc");

            Assert.False(result.Succeeded);
            Assert.Equal(new[] { "PasswordRequiresDigit", "PasswordRequiresNonAlphanumeric", "PasswordRequiresUpper", "PasswordTooShort" },
                Codes(result).Order());
        }

        [Theory]
        [InlineData("aA1!aa", true)]
        [InlineData("aA1!a", false)]
        public async Task ValidatePassword_draws_the_length_line_at_six_characters(string password, bool accepted)
        {
            using var h = new IdentityServiceHarness();

            Assert.Equal(accepted, (await Sut(h).ValidatePasswordAsync("new@example.com", password)).Succeeded);
        }

        [Fact]
        public async Task ValidatePassword_merges_the_errors_of_all_validators_and_shows_them_the_email()
        {
            using var h = new IdentityServiceHarness();
            h.Users.PasswordValidators.Add(new NotTheEmailValidator());

            var result = await Sut(h).ValidatePasswordAsync("a@b.c", "a@b.c");

            Assert.Contains("PasswordTooShort", Codes(result));
            Assert.Contains("PasswordIsEmail", Codes(result));
        }

        private sealed class NotTheEmailValidator : IPasswordValidator<MyHubUser>
        {
            public Task<IdentityResult> ValidateAsync(UserManager<MyHubUser> manager, MyHubUser user, string? password)
                => Task.FromResult(password == user.Email && password == user.UserName
                    ? IdentityResult.Failed(new IdentityError { Code = "PasswordIsEmail" })
                    : IdentityResult.Success);
        }

        // ---------------- ConfirmEmailAsync ----------------

        [Fact]
        public async Task ConfirmEmail_with_a_valid_token_confirms_the_account()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(confirmed: false);
            var token = await h.Users.GenerateEmailConfirmationTokenAsync(user);

            var result = await Sut(h).ConfirmEmailAsync(Dto(user), token);

            Assert.True(result.Succeeded);
            Assert.True((await h.StoredAsync(user)).EmailConfirmed);
        }

        [Theory]
        [InlineData("not-a-token")]
        [InlineData("")]
        public async Task ConfirmEmail_with_a_malformed_token_is_refused(string token)
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(confirmed: false);

            var result = await Sut(h).ConfirmEmailAsync(Dto(user), token);

            Assert.Equal(new[] { "InvalidToken" }, Codes(result));
            Assert.False((await h.StoredAsync(user)).EmailConfirmed);
        }

        [Fact]
        public async Task ConfirmEmail_with_the_token_of_another_user_is_refused()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(confirmed: false);
            var token = await h.Users.GenerateEmailConfirmationTokenAsync(await h.CreateUserAsync("other@example.com", confirmed: false));

            var result = await Sut(h).ConfirmEmailAsync(Dto(user), token);

            Assert.Equal(new[] { "InvalidToken" }, Codes(result));
            Assert.False((await h.StoredAsync(user)).EmailConfirmed);
        }

        [Fact]
        public async Task ConfirmEmail_with_the_same_token_twice_succeeds_and_stays_confirmed()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(confirmed: false);
            var token = await h.Users.GenerateEmailConfirmationTokenAsync(user);
            await Sut(h).ConfirmEmailAsync(Dto(user), token);

            var second = await Sut(h).ConfirmEmailAsync(Dto(user), token);

            Assert.True(second.Succeeded);
            Assert.True((await h.StoredAsync(user)).EmailConfirmed);
        }

        [Fact]
        public async Task ConfirmEmail_token_issued_before_a_security_stamp_change_is_no_longer_valid()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync(confirmed: false);
            var token = await h.Users.GenerateEmailConfirmationTokenAsync(user);
            await h.Users.UpdateSecurityStampAsync(user);

            var result = await Sut(h).ConfirmEmailAsync(Dto(user), token);

            Assert.Equal(new[] { "InvalidToken" }, Codes(result));
            Assert.False((await h.StoredAsync(user)).EmailConfirmed);
        }

        // ---------------- CountRecoveryCodesAsync ----------------

        [Fact]
        public async Task CountRecoveryCodes_returns_the_number_of_generated_codes()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);

            Assert.Equal(10, await Sut(h).CountRecoveryCodesAsync(Dto(user)));
        }

        [Fact]
        public async Task CountRecoveryCodes_for_an_unknown_user_throws_instead_of_reporting_a_count()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync();

            await Assert.ThrowsAnyAsync<ArgumentException>(
                () => Sut(h).CountRecoveryCodesAsync(Dto(Guid.NewGuid(), "viewer@example.com")));
        }

        [Fact]
        public async Task CountRecoveryCodes_is_zero_when_none_were_ever_generated()
        {
            using var h = new IdentityServiceHarness();

            Assert.Equal(0, await Sut(h).CountRecoveryCodesAsync(Dto(await h.CreateUserAsync())));
        }

        [Fact]
        public async Task CountRecoveryCodes_goes_down_by_one_when_a_code_is_used()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var codes = await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, 3);
            await h.Users.RedeemTwoFactorRecoveryCodeAsync(user, codes!.First());

            Assert.Equal(2, await Sut(h).CountRecoveryCodesAsync(Dto(user)));
        }

        // ---------------- CreateAsync ----------------

        [Fact]
        public async Task Create_stores_an_unconfirmed_account_with_the_password()
        {
            using var h = new IdentityServiceHarness();

            var result = await Sut(h).CreateAsync(Dto(Guid.Empty, "new@example.com"), NewPassword);

            Assert.True(result.Succeeded);
            var stored = await h.Users.FindByEmailAsync("new@example.com");
            Assert.Equal("new@example.com", stored!.UserName);
            Assert.False(stored.EmailConfirmed);
            Assert.True(await h.Users.CheckPasswordAsync(stored, NewPassword));
        }

        [Theory]
        [InlineData("new@example.com", "aA1!a", "PasswordTooShort")]
        [InlineData("not allowed@example.com", NewPassword, "InvalidUserName")]
        public async Task Create_with_a_weak_password_or_an_invalid_address_stores_nothing(string email, string password, string code)
        {
            using var h = new IdentityServiceHarness();

            var result = await Sut(h).CreateAsync(Dto(Guid.Empty, email), password);

            Assert.Equal(new[] { code }, Codes(result));
            Assert.Equal(0, await UserCountAsync(h));
        }

        [Fact]
        public async Task Create_treats_an_address_that_differs_only_in_case_as_a_duplicate()
        {
            using var h = new IdentityServiceHarness();
            await h.CreateUserAsync();

            var result = await Sut(h).CreateAsync(Dto(Guid.Empty, "VIEWER@example.com"), NewPassword);

            Assert.Equal(new[] { "DuplicateUserName" }, Codes(result));
            Assert.Equal(1, await UserCountAsync(h));
        }

        [Fact]
        public async Task Create_ignores_the_id_role_and_active_flag_of_the_dto()
        {
            using var h = new IdentityServiceHarness();
            await CreateRolesAsync(h, RoleNames.Admin);
            var id = Guid.NewGuid();

            await Sut(h).CreateAsync(Dto(id, "new@example.com", RoleNames.Admin, isActive: true), NewPassword);

            var stored = await h.Users.FindByEmailAsync("new@example.com");
            Assert.NotEqual(id.ToString(), stored!.Id);
            Assert.False(stored.EmailConfirmed);
            Assert.Empty(await h.Users.GetRolesAsync(stored));
        }
    }
}
