using Microsoft.Extensions.Configuration;
using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MyHub.VideoHosting.Services.Views
{
    /// <summary>
    /// Builds the viewer key that view de-duplication is keyed on (KAN-159):
    /// <list type="bullet">
    /// <item>signed in: <c>user:{userId}</c> (lower-cased);</item>
    /// <item>anonymous: <c>anon:{hex(SHA-256(dailySalt ‖ IP ‖ "\n" ‖ User-Agent))}</c>.</item>
    /// </list>
    /// The daily salt is <c>HMAC-SHA256(secret, "myhub-view-salt:" + yyyy-MM-dd)</c> over the UTC date, so it is
    /// identical on every instance and across restarts, rotates at 00:00 UTC, and is never persisted. Without
    /// the secret a stored anon key cannot be linked back to an IP (no rainbow table over the IPv4 space).
    /// <para>
    /// The secret is the config key <see cref="SecretConfigurationKey"/> (env <c>Views__AnonymousKeySecret</c>,
    /// deploy <c>.env</c>: <c>VIEWS_ANON_KEY_SECRET</c>). Its value is never logged.
    /// </para>
    /// </summary>
    public sealed class ViewerKeyDeriver
    {
        public const string SecretConfigurationKey = "Views:AnonymousKeySecret";
        public const int MinimumSecretLength = 32;

        // A User-Agent is attacker-controlled; bound the bytes hashed per request.
        private const int MaxUserAgentLength = 512;

        private readonly byte[] _secret;

        public ViewerKeyDeriver(string secret)
        {
            if (string.IsNullOrEmpty(secret)) throw new ArgumentException("A secret is required.", nameof(secret));
            _secret = Encoding.UTF8.GetBytes(secret);
        }

        /// <summary>TRUE when the instance runs on a random per-process secret (only outside Production).</summary>
        public bool IsEphemeral { get; private init; }

        /// <summary>
        /// Reads <see cref="SecretConfigurationKey"/> at startup. In Production a missing or short value throws (the
        /// API refuses to start, naming the key). Outside Production a missing value falls back to a random
        /// per-process secret (<see cref="IsEphemeral"/>): anonymous dedup then resets on restart and differs
        /// between instances, which is acceptable for local dev and tests only.
        /// </summary>
        public static ViewerKeyDeriver FromConfiguration(IConfiguration configuration, bool isProduction)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));
            var secret = configuration[SecretConfigurationKey];

            if (string.IsNullOrWhiteSpace(secret))
            {
                if (isProduction)
                    throw new InvalidOperationException(
                        $"Configuration '{SecretConfigurationKey}' (env Views__AnonymousKeySecret, .env VIEWS_ANON_KEY_SECRET) is not set. " +
                        "Production requires it to salt anonymous view keys (KAN-159). Generate one with: openssl rand -hex 32");
                return new ViewerKeyDeriver(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))) { IsEphemeral = true };
            }

            if (isProduction && secret.Length < MinimumSecretLength)
                throw new InvalidOperationException(
                    $"Configuration '{SecretConfigurationKey}' is too short: at least {MinimumSecretLength} characters are required " +
                    "in Production (the value itself is deliberately not logged).");

            return new ViewerKeyDeriver(secret);
        }

        public static string ForUser(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentException("A user id is required.", nameof(userId));
            return "user:" + userId.Trim().ToLowerInvariant();
        }

        public string ForAnonymous(string clientIp, string? userAgent, DateTimeOffset nowUtc)
        {
            var ua = userAgent ?? string.Empty;
            if (ua.Length > MaxUserAgentLength) ua = ua[..MaxUserAgentLength];

            var salt = DailySalt(DateOnly.FromDateTime(nowUtc.UtcDateTime));
            var material = Encoding.UTF8.GetBytes((clientIp ?? string.Empty) + "\n" + ua);

            var buffer = new byte[salt.Length + material.Length];
            Buffer.BlockCopy(salt, 0, buffer, 0, salt.Length);
            Buffer.BlockCopy(material, 0, buffer, salt.Length, material.Length);

            return "anon:" + Convert.ToHexString(SHA256.HashData(buffer)).ToLowerInvariant();
        }

        /// <summary>The salt for one UTC day. Exposed for tests; never persist it.</summary>
        public byte[] DailySalt(DateOnly utcDate) =>
            HMACSHA256.HashData(_secret,
                Encoding.UTF8.GetBytes("myhub-view-salt:" + utcDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
    }
}
