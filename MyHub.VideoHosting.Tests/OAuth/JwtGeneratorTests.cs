using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Text;
using MyHub.VideoHosting.Services.OAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace MyHub.VideoHosting.Tests.OAuth
{
    // JwtGenerator mints the stac (access token) + the refresh-token material. These assert the exact
    // claim/issuer/audience/expiry contract the JwtBearer scheme (and AuthController.CheckAuthentication)
    // validate against, that a genuine signature verifies, and that ANY tamper is rejected.
    public class JwtGeneratorTests
    {
        private const string Secret = "unit-test-signing-key-please-32b+long-enough-for-hs256";
        private static readonly Guid UserId = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");
        private static readonly Guid ClientId = Guid.Parse("bbbbbbbb-5555-6666-7777-888888888888");
        private const string Issuer = "https://api.test.local";

        private static IConfiguration Cfg(string? secret) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["JWTSecretKey"] = secret }).Build();

        private static string Mint(string userRole = "admin", string email = "user@Test.Local")
            => new JwtGenerator().GenerateAccessToken(UserId, email, ClientId, Cfg(Secret), Issuer, userRole);

        [Fact]
        public void AccessToken_carries_the_expected_claims_issuer_and_audience()
        {
            var token = Mint(userRole: "subscriber", email: "Alice@Example.com");
            var handler = new JwtSecurityTokenHandler();

            // Validate (maps the short JWT claim names back to the ClaimTypes.* URIs, exactly as JwtBearer does)
            // so we assert on the claims the app actually reads.
            var principal = handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true, ValidIssuer = Issuer,
                ValidateAudience = true, ValidAudience = ClientId.ToString().ToUpperInvariant(),
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)),
            }, out var validated);

            // NameIdentifier + client_id + audience are UPPERCASED; email is uppercased; role passes through verbatim.
            Assert.Equal(UserId.ToString().ToUpperInvariant(), principal.FindFirstValue(ClaimTypes.NameIdentifier));
            Assert.Equal(ClientId.ToString().ToUpperInvariant(), principal.FindFirstValue("client_id"));
            Assert.Equal("ALICE@EXAMPLE.COM", principal.FindFirstValue(ClaimTypes.Email));
            Assert.Equal("subscriber", principal.FindFirstValue(ClaimTypes.Role));
            Assert.Equal(Issuer, ((JwtSecurityToken)validated).Issuer);
            Assert.Contains(ClientId.ToString().ToUpperInvariant(), ((JwtSecurityToken)validated).Audiences);
        }

        [Fact]
        public void A_comma_joined_role_becomes_one_role_claim_per_role_in_order()
        {
            // Creator role: "subscriber,creator" must reach the stac as TWO role claims, so [Authorize(Roles=...)]
            // sees creator while RoleClaims.CanonicalRole (admin wins, else the FIRST claim) still reports the
            // subscription tier to every existing consumer.
            var principal = new JwtSecurityTokenHandler().ValidateToken(Mint(userRole: " subscriber, creator ,creator"),
                new TokenValidationParameters
                {
                    ValidIssuer = Issuer, ValidAudience = ClientId.ToString().ToUpperInvariant(),
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)),
                }, out _);

            Assert.Equal(new[] { "subscriber", "creator" }, principal.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray());
            Assert.True(principal.IsInRole("creator"));
            Assert.Equal("subscriber", MyHub.VideoHosting.Contracts.Authorization.RoleClaims.CanonicalRole(principal));
        }

        [Fact]
        public void AccessToken_expires_about_one_hour_out()
        {
            var before = DateTime.UtcNow;
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(Mint());
            // ~1h ahead (allow a generous window for slow CI / clock skew).
            Assert.InRange(jwt.ValidTo, before.AddMinutes(55), before.AddMinutes(65));
        }

        [Fact]
        public void AccessToken_signature_validates_with_the_configured_secret()
        {
            var token = Mint();
            var principal = new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = ClientId.ToString().ToUpperInvariant(),
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)),
            }, out _);

            Assert.NotNull(principal);
            Assert.Equal(UserId.ToString().ToUpperInvariant(), principal.FindFirstValue(ClaimTypes.NameIdentifier));
        }

        [Fact]
        public void AccessToken_with_a_tampered_signature_is_rejected()
        {
            var token = Mint();
            var parts = token.Split('.');
            // Corrupt the signature segment — the HMAC no longer matches the header+payload.
            var chars = parts[2].ToCharArray();
            chars[0] = chars[0] == 'A' ? 'B' : 'A';
            var tampered = $"{parts[0]}.{parts[1]}.{new string(chars)}";

            Assert.ThrowsAny<SecurityTokenException>(() => new JwtSecurityTokenHandler().ValidateToken(tampered,
                new TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = false,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)),
                }, out _));
        }

        [Fact]
        public void AccessToken_signed_with_a_different_secret_fails_validation()
        {
            var token = Mint();
            Assert.ThrowsAny<SecurityTokenException>(() => new JwtSecurityTokenHandler().ValidateToken(token,
                new TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = false,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("a-totally-different-32byte+signing-secret-value")),
                }, out _));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        // Shorter than the 32 UTF-8 bytes HS256 requires — rejected the same way as a missing key.
        [InlineData("too-short-for-hs256")]
        public void AccessToken_throws_when_the_secret_is_missing_or_too_short(string? secret)
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                new JwtGenerator().GenerateAccessToken(UserId, "u@t.local", ClientId, Cfg(secret), Issuer, "admin"));

            // The message names the config key but must NEVER echo the secret value itself.
            Assert.Contains(JwtSigningKey.ConfigurationKey, ex.Message);
            if (!string.IsNullOrWhiteSpace(secret)) Assert.DoesNotContain(secret, ex.Message);
        }

        [Fact]
        public void RefreshToken_is_bound_to_the_user_and_expires_after_creation()
        {
            var rt = new JwtGenerator().GenerateRefreshToken(UserId);

            Assert.Equal(UserId, rt.UserId);
            Assert.True(rt.ExpirationDate > rt.CreationDate);
            // ~8h validity window baked into the generator.
            Assert.InRange(rt.ExpirationDate - rt.CreationDate, TimeSpan.FromHours(7.9), TimeSpan.FromHours(8.1));
            Assert.NotEqual(Guid.Empty, rt.Id);
        }

        [Fact]
        public void RefreshToken_values_differ_across_calls()
        {
            var a = new JwtGenerator().GenerateRefreshToken(UserId);
            var b = new JwtGenerator().GenerateRefreshToken(UserId);
            Assert.NotEqual(a.Token, b.Token);
            Assert.NotEqual(a.Id, b.Id);
        }

        [Fact]
        public void RefreshTokens_are_unique_43_char_base64url_encodings_of_32_random_bytes()
        {
            const int count = 10_000;
            var generator = new JwtGenerator();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (var i = 0; i < count; i++)
            {
                var token = generator.GenerateRefreshToken(UserId).Token;

                // 32 bytes -> base64url without padding = 43 chars from [A-Za-z0-9_-] only (cookie/URL-safe).
                Assert.Equal(43, token.Length);
                Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
                // Decodes back to exactly 256 bits: the bytes are encoded 1:1, not mapped through an alphabet.
                Assert.Equal(32, Base64UrlEncoder.DecodeBytes(token).Length);
                Assert.True(seen.Add(token), $"duplicate refresh token after {i} generations");
            }

            Assert.Equal(count, seen.Count);
        }
    }
}
