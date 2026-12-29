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
    // AccessTokenService is the seam AuthController mints stac through. It delegates to JwtGenerator, so this
    // asserts the delegation actually yields a valid, correctly-claimed token (over the real generator).
    public class AccessTokenServiceTests
    {
        private const string Secret = "unit-test-signing-key-please-32b+long-enough-for-hs256";

        private static IConfiguration Cfg() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["JWTSecretKey"] = Secret }).Build();

        [Fact]
        public void GetNewAccessToken_returns_a_valid_signed_token_with_the_expected_identity()
        {
            var userId = Guid.NewGuid();
            var clientId = Guid.NewGuid();
            var issuer = "https://api.test.local";
            var svc = new AccessTokenService(new JwtGenerator());

            var token = svc.GetNewAccessToken(userId, "person@test.local", clientId, Cfg(), issuer, "subscriber");

            var principal = new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true, ValidIssuer = issuer,
                ValidateAudience = true, ValidAudience = clientId.ToString().ToUpperInvariant(),
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)),
            }, out _);

            Assert.Equal(userId.ToString().ToUpperInvariant(), principal.FindFirstValue(ClaimTypes.NameIdentifier));
            Assert.Equal("subscriber", principal.FindFirstValue(ClaimTypes.Role));
            Assert.Equal("PERSON@TEST.LOCAL", principal.FindFirstValue(ClaimTypes.Email));
        }
    }
}
