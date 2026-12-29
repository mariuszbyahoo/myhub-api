using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using MyHub.VideoHosting.API.Attributes;
using MyHub.VideoHosting.Contracts.Authorization;
using Hangfire;
using Hangfire.Dashboard;
using Hangfire.InMemory;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // The Hangfire dashboard mounts before UseAuthentication, so its filter validates the stac cookie itself with the
    // JwtBearer parameters. A forged, expired or non-admin token must never open the dashboard.
    public class HangfireDashboardAuthorizationFilterTests
    {
        private const string Issuer = "https://api.test.local";
        private const string Audience = "myhub";
        private static readonly SymmetricSecurityKey Key = new(Encoding.UTF8.GetBytes("test-signing-key-0123456789abcdef0123456789"));
        private static readonly SymmetricSecurityKey OtherKey = new(Encoding.UTF8.GetBytes("another-signing-key-0123456789abcdef012345"));

        private static string Token(IEnumerable<string> roles, SecurityKey? key = null, DateTime? expires = null)
        {
            var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, "user-1") };
            foreach (var role in roles) claims.Add(new Claim(ClaimTypes.Role, role));
            var now = DateTime.UtcNow;
            var exp = expires ?? now.AddMinutes(10);
            var token = new JwtSecurityToken(Issuer, Audience, claims,
                notBefore: exp < now ? exp.AddMinutes(-10) : now, expires: exp,
                signingCredentials: new SigningCredentials(key ?? Key, SecurityAlgorithms.HmacSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        private static DashboardContext Dashboard(string? stac)
        {
            var services = new ServiceCollection();
            services.AddOptions();
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o => o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = Issuer,
                ValidAudience = Audience,
                IssuerSigningKey = Key,
                ValidateIssuerSigningKey = true,
                ClockSkew = TimeSpan.Zero,
            });
            var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            if (stac != null) http.Request.Headers.Cookie = "stac=" + stac;
            return new AspNetCoreDashboardContext(new InMemoryStorage(), new DashboardOptions(), http);
        }

        private static bool Authorize(string? stac) => new HangfireDashboardAuthorizationFilter().Authorize(Dashboard(stac));

        [Fact]
        public void A_valid_admin_token_opens_the_dashboard() => Assert.True(Authorize(Token(new[] { RoleNames.Admin })));

        [Fact]
        public void A_valid_token_without_the_admin_role_is_refused() => Assert.False(Authorize(Token(new[] { "subscriber" })));

        [Fact]
        public void An_unsigned_admin_token_is_refused()
        {
            var unsigned = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(Issuer, Audience,
                new[] { new Claim(ClaimTypes.Role, RoleNames.Admin) }, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(10)));

            Assert.False(Authorize(unsigned));
        }

        [Fact]
        public void An_admin_token_signed_with_another_key_is_refused()
            => Assert.False(Authorize(Token(new[] { RoleNames.Admin }, key: OtherKey)));

        [Fact]
        public void An_expired_admin_token_is_refused()
            => Assert.False(Authorize(Token(new[] { RoleNames.Admin }, expires: DateTime.UtcNow.AddSeconds(-5))));

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not-a-jwt")]
        public void A_missing_blank_or_unreadable_cookie_is_refused(string? stac) => Assert.False(Authorize(stac));

        [Fact]
        public void Admin_in_any_of_several_role_claims_opens_the_dashboard()
            => Assert.True(Authorize(Token(new[] { "subscriber", "ADMIN" })));
    }
}
