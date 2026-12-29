using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Text;

namespace MyHub.VideoHosting.Services.OAuth
{
    /// <summary>
    /// Single source of truth for the HS256 signing key behind the stac access token.
    /// Every place that mints or validates a stac (JwtGenerator, the JwtBearer scheme in Program.cs,
    /// AuthController.CheckAuthentication) reads the key through here, so the key name, the encoding
    /// (raw UTF-8 bytes) and the length rule can never drift apart between call sites.
    ///
    /// HS256 requires a key of at least 256 bits: a shorter key makes the signature cheaper to brute
    /// force AND is rejected outright by IdentityModel when signing. Validating at startup turns what
    /// used to be a first-login-in-production 500 into a container that refuses to boot.
    ///
    /// SECURITY: the key value itself is NEVER included in an exception message or a log line — the
    /// messages below only ever mention the config key name and the observed byte length.
    /// </summary>
    public static class JwtSigningKey
    {
        /// <summary>Configuration/environment key holding the signing secret.</summary>
        public const string ConfigurationKey = "JWTSecretKey";

        /// <summary>HS256 operates on a 256-bit key; anything shorter is not a valid HMAC-SHA256 key.</summary>
        public const int MinimumLengthInBytes = 32;

        /// <summary>
        /// Reads and validates the configured signing secret.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The key is missing/blank, or its UTF-8 representation is shorter than <see cref="MinimumLengthInBytes"/> bytes.
        /// </exception>
        public static string Read(IConfiguration configuration)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));

            var secret = configuration[ConfigurationKey];

            if (string.IsNullOrWhiteSpace(secret))
            {
                throw new InvalidOperationException(
                    $"Configuration value '{ConfigurationKey}' is missing or blank. The API cannot sign or validate " +
                    $"access tokens without it. Set it to a random secret of at least {MinimumLengthInBytes} bytes " +
                    "(UTF-8) — see deploy/docker-compose.yml (JWT_SECRET_KEY).");
            }

            // Note: byte length, not character length — non-ASCII characters take more than one byte,
            // and it is the byte count that HMAC-SHA256 cares about.
            var lengthInBytes = Encoding.UTF8.GetByteCount(secret);

            if (lengthInBytes < MinimumLengthInBytes)
            {
                throw new InvalidOperationException(
                    $"Configuration value '{ConfigurationKey}' is too short: {lengthInBytes} UTF-8 bytes, " +
                    $"HS256 requires at least {MinimumLengthInBytes}. Replace it with a longer random secret " +
                    "(the value itself is deliberately not logged).");
            }

            return secret;
        }

        /// <summary>
        /// Builds the <see cref="SymmetricSecurityKey"/> used for signing and for
        /// <c>TokenValidationParameters.IssuerSigningKey</c>. Validates via <see cref="Read"/> first.
        /// </summary>
        public static SymmetricSecurityKey Create(IConfiguration configuration)
            => new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Read(configuration)));
    }
}
