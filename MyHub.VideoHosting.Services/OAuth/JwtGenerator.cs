using System.Linq;
using System.Collections.Generic;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;

namespace MyHub.VideoHosting.Services.OAuth
{
    public class JwtGenerator : IJWTGenerator
    {
        private const int RefreshTokenBytes = 32;

        public string GenerateAccessToken(Guid userId, string userEmail, Guid clientId, IConfiguration configuration, string issuer, string userRole)
        {
            // Key read + validation (present, >= 32 UTF-8 bytes) lives in one place — see JwtSigningKey.
            var key = JwtSigningKey.Create(configuration);

            var tokenHandler = new JwtSecurityTokenHandler();
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString().ToUpperInvariant()),
                new Claim("client_id", clientId.ToString().ToUpperInvariant()),
                new Claim(ClaimTypes.Email, userEmail.ToUpperInvariant()),
            };
            // One role claim PER role (userRole may be comma-joined, e.g. "subscriber,creator"), so
            // [Authorize(Roles = ...)] and IsInRole see each role. Order is preserved: the first claim is the
            // primary (subscription) role, which RoleClaims.CanonicalRole reports when the user is not admin.
            foreach (var role in SplitRoles(userRole))
                claims.Add(new Claim(ClaimTypes.Role, role));

            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Expires = DateTime.UtcNow.AddHours(1),
                Issuer = issuer,
                Audience = clientId.ToString().ToUpperInvariant(),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature)
            };
            var token = tokenHandler.CreateToken(tokenDescriptor);
            return tokenHandler.WriteToken(token);
        }

        internal static IEnumerable<string> SplitRoles(string? userRole) =>
            (userRole ?? string.Empty).Split(',')
                .Select(r => r.Trim())
                .Where(r => r.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase);

        public RefreshTokenDto GenerateRefreshToken(Guid userId)
        {
            // 256 bits straight from the CSPRNG, encoded as base64url without padding (43 chars, cookie/URL-safe).
            // Every byte maps to output bits 1:1 — no alphabet indexing, so no modulo bias.
            var token = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(RefreshTokenBytes));

            var refreshToken = new RefreshTokenDto(Guid.NewGuid(), userId, token, DateTime.UtcNow, DateTime.UtcNow.AddHours(8));

            return refreshToken;
        }
    }
}
