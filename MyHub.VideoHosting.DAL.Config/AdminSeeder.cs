using MyHub.VideoHosting.DAL.DAOs.OAuth;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.DAL.Config
{
    /// <summary>
    /// Seeds the admin account (create-if-missing) during <c>MigrateAndPopulateDatabase</c>.
    ///
    /// There is no default password (KAN-174). When the admin for <c>AdminEmail</c> does not exist yet:
    /// <list type="bullet">
    /// <item>a configured <c>ADMIN_PASSWORD</c> is used;</item>
    /// <item>with no configured password and another admin already present, seeding is skipped (Information
    /// log) — dev/prod already have their admin and must keep booting without the key;</item>
    /// <item>with no configured password and no admin at all, Production refuses to start, while any other
    /// environment generates a random one-off password (only the fact is logged, never the value).</item>
    /// </list>
    /// A failed create is logged at Error with the Identity error codes/descriptions, and in Production
    /// startup fails if there is still no admin afterwards.
    ///
    /// An existing admin is never re-passworded. The password value never reaches a log or exception message.
    /// </summary>
    public static class AdminSeeder
    {
        /// <summary>Config key name, used in messages only. Mirrors <c>Services.IdP.AdminPassword.ConfigurationKey</c>.</summary>
        public const string PasswordConfigurationKey = "ADMIN_PASSWORD";

        public const string AdminRole = "admin";

        public static async Task SeedAsync(
            UserManager<MyHubUser> userManager,
            string adminEmail,
            string? configuredPassword,
            bool isProduction,
            ILogger logger)
        {
            if (await userManager.FindByEmailAsync(adminEmail) != null)
            {
                return;
            }

            var password = configuredPassword;
            if (string.IsNullOrWhiteSpace(password))
            {
                if ((await userManager.GetUsersInRoleAsync(AdminRole)).Count > 0)
                {
                    logger.LogInformation(
                        "Admin seed skipped: '{Key}' is not configured and an admin account already exists.",
                        PasswordConfigurationKey);
                    return;
                }

                if (isProduction)
                {
                    throw new InvalidOperationException(
                        $"Configuration value '{PasswordConfigurationKey}' is missing and no admin account exists " +
                        "yet. A Production instance refuses to start rather than run without an admin. Set " +
                        $"'{PasswordConfigurationKey}' to a per-instance secret (see deploy/.env.example) and restart.");
                }

                password = GeneratePassword();
                logger.LogWarning(
                    "'{Key}' is not configured; the admin account was seeded with a randomly generated password " +
                    "that is not logged. Set '{Key}' (user-secrets or env var) before first run, or reset the " +
                    "password through the account flow.",
                    PasswordConfigurationKey, PasswordConfigurationKey);
            }

            var adminUser = new MyHubUser { UserName = adminEmail, Email = adminEmail, EmailConfirmed = true };
            var created = await userManager.CreateAsync(adminUser, password);
            if (created.Succeeded)
            {
                var roleAdded = await userManager.AddToRoleAsync(adminUser, AdminRole);
                if (!roleAdded.Succeeded)
                {
                    logger.LogError("Admin seed: adding the admin role failed: {Errors}", Describe(roleAdded));
                }
            }
            else
            {
                logger.LogError("Admin seed: creating the admin account failed: {Errors}", Describe(created));
            }

            if (isProduction && (await userManager.GetUsersInRoleAsync(AdminRole)).Count == 0)
            {
                throw new InvalidOperationException(
                    "Admin seed failed and no admin account exists. A Production instance refuses to start " +
                    "without an admin; see the preceding error log for the Identity errors.");
            }
        }

        // Identity error codes + descriptions only. The default password validators never echo the password.
        private static string Describe(IdentityResult result) =>
            string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Description}"));

        // 32 chars covering every class the default Identity password policy requires.
        private static string GeneratePassword()
        {
            const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
            const string lower = "abcdefghijkmnopqrstuvwxyz";
            const string digits = "23456789";
            const string symbols = "!@#%^&*-_=+";
            const string all = upper + lower + digits + symbols;

            var chars = new char[32];
            chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
            chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
            chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
            chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];
            for (var i = 4; i < chars.Length; i++)
            {
                chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
            }
            RandomNumberGenerator.Shuffle(chars.AsSpan());
            return new string(chars);
        }
    }
}
