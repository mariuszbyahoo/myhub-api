using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.Services.IdP;
using MyHub.VideoHosting.Tests.IdP;
using Microsoft.AspNetCore.Identity;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// The member's personal data export (<see cref="MyHubUserManager.GetPersonalDataDictionaryToDownload"/>) carries the
    /// member's data and never a secret: no authenticator key, recovery code, password hash, security or concurrency
    /// stamp, or token.
    /// </summary>
    public class PersonalDataExportTests
    {
        private static readonly string[] ExpectedFields =
        {
            "Id", "UserName", "Email", "EmailConfirmed", "PhoneNumber", "PhoneNumberConfirmed", "TwoFactorEnabled",
            "CreatedAtUtc", "EmailConfirmedAtUtc", "LastSignInAtUtc",
        };

        private static async Task<(MyHubUser User, List<string> Secrets)> TwoFactorAccountWithSecretsAsync(IdentityServiceHarness h)
        {
            var user = await h.CreateUserAsync("me@example.com");
            var secrets = new List<string> { await h.EnableAuthenticatorAsync(user) };
            secrets.AddRange(await h.Users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10) ?? Array.Empty<string>());
            await h.Users.SetAuthenticationTokenAsync(user, "Google", "refresh_token", "stored-provider-token-value");
            secrets.Add("stored-provider-token-value");
            var stored = await h.StoredAsync(user);
            secrets.Add(stored.PasswordHash!);
            secrets.Add(stored.SecurityStamp!);
            secrets.Add(stored.ConcurrencyStamp!);
            return (user, secrets);
        }

        private static async Task<Dictionary<string, string>> ExportAsync(IdentityServiceHarness h, MyHubUser user)
        {
            var manager = new MyHubUserManager(h.Users);
            return await manager.GetPersonalDataDictionaryToDownload((await manager.FindByIdAsync(user.Id))!);
        }

        [Fact]
        public async Task PersonalData_of_a_two_factor_account_lists_the_members_fields_and_says_two_factor_is_on()
        {
            using var h = new IdentityServiceHarness();
            var (user, _) = await TwoFactorAccountWithSecretsAsync(h);

            var data = await ExportAsync(h, user);

            Assert.Equal(ExpectedFields.OrderBy(k => k), data.Keys.OrderBy(k => k));
            Assert.Equal("True", data["TwoFactorEnabled"]);
            Assert.Equal("me@example.com", data["Email"]);
        }

        [Fact]
        public async Task PersonalData_never_carries_a_secret_in_a_name_or_a_value()
        {
            using var h = new IdentityServiceHarness();
            var (user, secrets) = await TwoFactorAccountWithSecretsAsync(h);

            var data = await ExportAsync(h, user);

            Assert.Equal(15, secrets.Count); // key, ten recovery codes, stored token, hash, two stamps
            foreach (var secret in secrets)
                Assert.DoesNotContain(data, kv => kv.Value.Contains(secret, StringComparison.Ordinal) || kv.Key.Contains(secret, StringComparison.Ordinal));
            foreach (var word in new[] { "Authenticator", "Recovery", "Hash", "Stamp", "Token" })
                Assert.DoesNotContain(data.Keys, k => k.Contains(word, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task PersonalData_of_an_account_without_two_factor_says_it_is_off()
        {
            using var h = new IdentityServiceHarness();
            var user = await h.CreateUserAsync("plain@example.com");

            var data = await ExportAsync(h, user);

            Assert.Equal("False", data["TwoFactorEnabled"]);
            Assert.Equal(ExpectedFields.OrderBy(k => k), data.Keys.OrderBy(k => k));
        }

        [Fact]
        public async Task PersonalData_keeps_an_external_login_entry_and_still_no_secret()
        {
            using var h = new IdentityServiceHarness();
            var (user, secrets) = await TwoFactorAccountWithSecretsAsync(h);
            await h.Users.AddLoginAsync(user, new UserLoginInfo("Google", "google-subject-123", "Google"));

            var data = await ExportAsync(h, user);

            Assert.Equal("google-subject-123", data["Google external login provider key"]);
            Assert.Equal(ExpectedFields.Length + 1, data.Count);
            foreach (var secret in secrets)
                Assert.DoesNotContain(data.Values, v => v.Contains(secret, StringComparison.Ordinal));
        }
    }
}
