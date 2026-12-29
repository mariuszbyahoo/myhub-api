using System;
using System.Collections.Generic;
using System.Linq;
using MyHub.VideoHosting.API.Auth.AccountApi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // RR-API-11 (KAN-229): SPA origin allowlist, the CSRF check, and the /account ProblemDetails codes.
    public class AccountApiTests
    {
        private static IConfiguration Cfg(string? clientUrl)
            => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ClientUrl"] = clientUrl }).Build();

        // ---------------- SpaOrigins ----------------

        [Theory]
        [InlineData("https://acme.example.com", "https://acme.example.com", true)]
        [InlineData("https://acme.example.com/", "https://acme.example.com", true)]            // trailing slash in config
        [InlineData("https://Acme.Example.com", "https://acme.example.com", true)]             // host case
        [InlineData("https://acme.example.com:443", "https://acme.example.com", true)]         // default port in config
        [InlineData("https://acme.example.com", "https://evil.acme.example.com", false)]       // sibling subdomain
        [InlineData("https://acme.example.com", "https://acme.example.com.evil.com", false)]
        [InlineData("https://acme.example.com", "http://acme.example.com", false)]
        [InlineData("https://acme.example.com", "https://acme.example.com:8443", false)]
        [InlineData("https://acme.example.com", "null", false)]
        [InlineData("https://acme.example.com", "", false)]
        [InlineData("https://a.com;https://b.com", "https://b.com", true)]
        [InlineData("https://a.com, https://b.com", "https://b.com", true)]
        public void Origin_matching_is_exact_on_the_normalized_origin(string clientUrl, string origin, bool allowed)
        {
            var origins = SpaOrigins.Read(Cfg(clientUrl), isDevelopment: false, isProduction: false);
            Assert.Equal(allowed, origins.IsAllowed(origin));
        }

        [Fact]
        public void Development_also_allows_the_cra_dev_server()
        {
            Assert.True(SpaOrigins.Read(Cfg(null), isDevelopment: true, isProduction: false).IsAllowed(SpaOrigins.DevelopmentOrigin));
            Assert.False(SpaOrigins.Read(Cfg("https://x.com"), isDevelopment: false, isProduction: false).IsAllowed(SpaOrigins.DevelopmentOrigin));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ; , ")]
        [InlineData("http://acme.example.com")]
        [InlineData("https://acme.example.com,http://staging.acme.example.com")]
        [InlineData("acme.example.com")]
        public void Production_refuses_an_empty_or_non_https_client_url(string? clientUrl)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => SpaOrigins.Read(Cfg(clientUrl), isDevelopment: false, isProduction: true));
            Assert.Contains("'ClientUrl'", ex.Message);
        }

        [Fact]
        public void Production_accepts_https_origins_and_other_environments_are_not_checked()
        {
            Assert.Equal(new[] { "https://acme.example.com", "https://www.acme.example.com" },
                SpaOrigins.Read(Cfg("https://acme.example.com;https://www.acme.example.com/"), false, true).ClientOrigins);
            Assert.Empty(SpaOrigins.Read(Cfg(null), false, false).ClientOrigins);
        }

        // ---------------- RequireSpaOrigin.Check ----------------

        private static readonly SpaOrigins Origins = new(new[] { "https://acme.example.com" });

        private static HttpRequest Request(string? origin, string? csrf)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            if (origin != null) ctx.Request.Headers.Origin = origin;
            if (csrf != null) ctx.Request.Headers["X-CSRF"] = csrf;
            return ctx.Request;
        }

        [Fact]
        public void Allowed_origin_and_header_pass() => Assert.Null(RequireSpaOriginAttribute.Check(Request("https://acme.example.com", "1"), Origins));

        [Theory]
        [InlineData(null, "1")]
        [InlineData("", "1")]
        [InlineData("https://evil.acme.example.com", "1")]
        [InlineData("https://acme.example.com", null)]
        [InlineData("https://acme.example.com", "")]
        [InlineData("https://acme.example.com", "yes")]
        public void Anything_else_fails(string? origin, string? csrf)
            => Assert.NotNull(RequireSpaOriginAttribute.Check(Request(origin, csrf), Origins));

        [Fact]
        public void Two_origin_values_fail()
        {
            var req = Request(null, "1");
            req.Headers.Origin = new Microsoft.Extensions.Primitives.StringValues(new[] { "https://acme.example.com", "https://evil.com" });
            Assert.NotNull(RequireSpaOriginAttribute.Check(req, Origins));
        }

        // ---------------- AccountProblems ----------------

        [Theory]
        [InlineData(400, true, "validation_failed")]
        [InlineData(400, false, "bad_request")]
        [InlineData(401, false, "unauthorized")]
        [InlineData(403, false, "forbidden")]
        [InlineData(404, false, "not_found")]
        [InlineData(405, false, "method_not_allowed")]
        [InlineData(415, false, "unsupported_media_type")]
        [InlineData(429, false, "rate_limited")]
        [InlineData(500, false, "server_error")]
        [InlineData(503, false, "server_error")]
        public void Framework_problems_get_a_generic_code(int status, bool hasErrors, string code)
            => Assert.Equal(code, AccountProblems.DefaultCodeFor(status, hasErrors));

        [Fact]
        public void Identity_password_codes_pass_through_under_password()
        {
            var errors = AccountProblems.PasswordErrors(new[]
            {
                new IdentityError { Code = "PasswordTooShort" },
                new IdentityError { Code = "PasswordRequiresDigit" },
                new IdentityError { Code = "PasswordTooShort" },
            });
            Assert.Equal(new[] { "password" }, errors.Keys.ToArray());
            Assert.Equal(new[] { "PasswordTooShort", "PasswordRequiresDigit" }, errors["password"]);
        }

        [Fact]
        public void Error_codes_are_unique_snake_case()
        {
            var codes = typeof(AccountErrorCodes).GetFields()
                .Where(f => f.IsLiteral && f.Name != nameof(AccountErrorCodes.PasswordField))
                .Select(f => (string)f.GetRawConstantValue()!).ToArray();
            Assert.Equal(codes.Length, codes.Distinct().Count());
            Assert.All(codes, c => Assert.Matches("^[a-z]+(_[a-z0-9]+)*$", c));
        }
    }
}
