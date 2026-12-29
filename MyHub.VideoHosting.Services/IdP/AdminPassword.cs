using Microsoft.Extensions.Configuration;
using System;

namespace MyHub.VideoHosting.Services.IdP
{
    /// <summary>
    /// Single source of truth for reading the seeded admin account's password (the <c>ADMIN_PASSWORD</c>
    /// config key / env var consumed by <c>DALExtensions.MigrateAndPopulateDatabase</c>). Read once at
    /// startup so the rule lives in one place instead of being re-derived at every call site.
    ///
    /// WHY: there is no default password any more (KAN-174). A well-known admin credential on a
    /// customer-facing instance is a full compromise of the tenant, so the value only ever comes from
    /// configuration.
    ///
    /// A MISSING value is not decided here: it only matters when the admin account still has to be created,
    /// and only the seeder knows that. <c>AdminSeeder</c> fails startup in Production when it must create the
    /// admin without a configured password, starts normally when an admin already exists, and generates a
    /// random one-off password outside Production.
    ///
    /// IMPORTANT — the seeder is create-if-missing: once the admin row exists, changing <c>ADMIN_PASSWORD</c>
    /// does NOT rewrite the stored hash, and nothing here attempts to mutate an existing account. An instance
    /// already seeded with a weak password must have it rotated through the normal account flow.
    ///
    /// SECURITY: the password value is NEVER included in an exception message or a log line — the messages
    /// below only ever mention the config key name and the rule that was broken.
    /// </summary>
    public static class AdminPassword
    {
        /// <summary>Configuration/environment key holding the seed password for the admin account.</summary>
        public const string ConfigurationKey = "ADMIN_PASSWORD";

        /// <summary>Minimum length (characters) accepted in Production.</summary>
        public const int MinimumLength = 12;

        /// <summary>
        /// Reads the configured admin seed password, or <c>null</c> when the key is missing or blank.
        ///
        /// In Production a configured value is validated (at least <see cref="MinimumLength"/> characters)
        /// and an invalid one throws. Outside Production a configured value is returned as-is.
        /// </summary>
        /// <param name="configuration">Application configuration.</param>
        /// <param name="isProduction">
        /// <c>true</c> when the host environment is Production (<c>IHostEnvironment.IsProduction()</c>).
        /// </param>
        /// <exception cref="InvalidOperationException">
        /// Production only: the value is set but shorter than <see cref="MinimumLength"/> characters.
        /// </exception>
        public static string? Read(IConfiguration configuration, bool isProduction)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));

            var password = configuration[ConfigurationKey];

            if (string.IsNullOrWhiteSpace(password))
            {
                return null;
            }

            if (isProduction && password.Length < MinimumLength)
            {
                throw new InvalidOperationException(
                    $"Configuration value '{ConfigurationKey}' is too short: {password.Length} characters, " +
                    $"at least {MinimumLength} are required in Production (the value itself is deliberately " +
                    "not logged).");
            }

            return password;
        }
    }
}
