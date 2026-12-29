using System;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // Test backfill (batch 3): AccountPasswordResetService over the real Identity stack (IdentityServiceHarness).
    public class AccountPasswordResetServiceTests
    {
        private const string NewPassword = "Reset!Passw0rd-3";

        [Fact]
        public async Task ResetPassword_with_a_valid_token_sets_the_password_and_signs_out_every_device()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var token = await h.Users.GeneratePasswordResetTokenAsync(user);

            var result = await h.PasswordResetService().ResetPasswordAsync(Guid.Parse(user.Id), token, NewPassword);

            Assert.True(result.Succeeded);
            Assert.True(await h.Users.CheckPasswordAsync(await h.ReloadAsync(user), NewPassword));
            var revoke = Assert.Single(h.RefreshTokens.Calls);
            Assert.Equal(("RevokeAllForUser", Guid.Parse(user.Id)), (revoke.Method.Name, (Guid)revoke.Args[0]!));
        }

        [Fact]
        public async Task ResetPassword_for_an_unknown_user_is_an_invalid_token()
        {
            using var h = new IdentityServiceHarness();

            var result = await h.PasswordResetService().ResetPasswordAsync(Guid.NewGuid(), "token", NewPassword);

            Assert.Equal("InvalidToken", Assert.Single(result.Errors).Code);
            Assert.Empty(h.RefreshTokens.Calls);
        }

        [Fact]
        public async Task ResetPassword_with_a_wrong_token_fails_keeps_the_password_and_revokes_nothing()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();

            var result = await h.PasswordResetService().ResetPasswordAsync(Guid.Parse(user.Id), "not-a-token", NewPassword);

            Assert.Contains(result.Errors, e => e.Code == "InvalidToken");
            Assert.True(await h.Users.CheckPasswordAsync(await h.ReloadAsync(user), IdentityServiceHarness.Password));
            Assert.Empty(h.RefreshTokens.Calls);
        }

        [Fact]
        public async Task ResetPassword_to_a_password_breaking_the_policy_fails_and_revokes_nothing()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var token = await h.Users.GeneratePasswordResetTokenAsync(user);

            var result = await h.PasswordResetService().ResetPasswordAsync(Guid.Parse(user.Id), token, "short");

            Assert.Contains(result.Errors, e => e.Code == "PasswordTooShort");
            Assert.Empty(h.RefreshTokens.Calls);
        }

        [Fact]
        public async Task ResetPassword_clears_a_brute_force_lockout()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            await h.LockOutAsync(user);
            var token = await h.Users.GeneratePasswordResetTokenAsync(await h.ReloadAsync(user));

            Assert.True((await h.PasswordResetService().ResetPasswordAsync(Guid.Parse(user.Id), token, NewPassword)).Succeeded);

            var reloaded = await h.ReloadAsync(user);
            Assert.False(await h.Users.IsLockedOutAsync(reloaded));
            Assert.Equal(0, await h.Users.GetAccessFailedCountAsync(reloaded));
        }

        [Fact]
        public async Task ResetPassword_token_works_only_once()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync();
            var token = await h.Users.GeneratePasswordResetTokenAsync(user);
            var service = h.PasswordResetService();
            await service.ResetPasswordAsync(Guid.Parse(user.Id), token, NewPassword);

            var again = await service.ResetPasswordAsync(Guid.Parse(user.Id), token, "Another!Passw0rd-4");

            Assert.False(again.Succeeded);
            Assert.True(await h.Users.CheckPasswordAsync(await h.ReloadAsync(user), NewPassword));
        }
    }
}
