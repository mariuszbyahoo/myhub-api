using System;
using System.Collections.Generic;
using MyHub.VideoHosting.API.Auth.AccountApi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // RR-API-11 (design §2.3): SpaOrigins and the RequireSpaOrigin CSRF filter, called directly. Origin matching and the
    // Production rules through Read are in AccountApiTests.
    public class SpaOriginsTests
    {
        private static IConfiguration Cfg(string? clientUrl)
            => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ClientUrl"] = clientUrl }).Build();

        // ---------------- constructor ----------------

        [Fact]
        public void Ctor_normalizes_and_deduplicates_the_client_origins()
        {
            var origins = new SpaOrigins(new[] { "https://Acme.Example.com/", "https://acme.example.com:443", " https://www.acme.example.com " });

            Assert.Equal(new[] { "https://acme.example.com", "https://www.acme.example.com" }, origins.ClientOrigins);
        }

        [Fact]
        public void Ctor_refuses_a_null_list() => Assert.Throws<ArgumentNullException>(() => new SpaOrigins(null!));

        [Fact]
        public void Ctor_with_no_origins_allows_only_the_dev_server_when_asked()
        {
            Assert.Empty(new SpaOrigins(Array.Empty<string>()).AllowedOrigins);
            Assert.Equal(new[] { SpaOrigins.DevelopmentOrigin }, new SpaOrigins(Array.Empty<string>(), includeDevelopmentOrigin: true).AllowedOrigins);
        }

        [Fact]
        public void Ctor_keeps_a_non_url_entry_lower_cased_and_drops_blank_ones()
        {
            var origins = new SpaOrigins(new[] { "Acme.Example.com/", "  ", "/" });

            Assert.Equal(new[] { "acme.example.com" }, origins.ClientOrigins);
        }

        [Fact]
        public void Ctor_keeps_a_non_default_port()
            => Assert.Equal(new[] { "https://acme.example.com:8443" }, new SpaOrigins(new[] { "https://acme.example.com:8443/app" }).ClientOrigins);

        // ---------------- Read ----------------

        [Fact]
        public void Read_refuses_a_null_configuration()
            => Assert.Throws<ArgumentNullException>(() => SpaOrigins.Read(null!, isDevelopment: false, isProduction: false));

        [Fact]
        public void Read_in_production_and_development_at_once_validates_and_adds_the_dev_server()
        {
            var origins = SpaOrigins.Read(Cfg("https://acme.example.com"), isDevelopment: true, isProduction: true);

            Assert.True(origins.IsAllowed(SpaOrigins.DevelopmentOrigin));
            Assert.Equal(new[] { "https://acme.example.com" }, origins.ClientOrigins);
        }

        [Fact]
        public void Read_outside_production_accepts_http_origins()
            => Assert.True(SpaOrigins.Read(Cfg("http://localhost:3000"), isDevelopment: false, isProduction: false).IsAllowed("http://localhost:3000"));

        // ---------------- ValidateForProduction ----------------

        [Fact]
        public void ValidateForProduction_accepts_https_entries()
            => Assert.Null(Record.Exception(() => SpaOrigins.ValidateForProduction(new[] { "https://acme.example.com", "https://www.acme.example.com:8443" })));

        [Fact]
        public void ValidateForProduction_refuses_http_and_names_the_scheme()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => SpaOrigins.ValidateForProduction(new[] { "https://a.com", "http://b.com" }));

            Assert.Contains("'http' origin ('b.com')", ex.Message);
        }

        [Fact]
        public void ValidateForProduction_refuses_an_empty_list()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => SpaOrigins.ValidateForProduction(Array.Empty<string>()));

            Assert.Contains("is empty", ex.Message);
        }

        [Theory]
        [InlineData("acme.example.com")]
        [InlineData("/relative")]
        public void ValidateForProduction_refuses_an_entry_that_is_not_an_absolute_url(string entry)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => SpaOrigins.ValidateForProduction(new[] { entry }));

            Assert.Contains("not an absolute URL", ex.Message);
        }

        // ---------------- Split ----------------

        [Fact]
        public void Split_separates_on_commas_and_semicolons()
            => Assert.Equal(new[] { "https://a.com", "https://b.com", "https://c.com" }, SpaOrigins.Split("https://a.com,https://b.com;https://c.com"));

        [Fact]
        public void Split_of_separators_only_yields_nothing()
            => Assert.Empty(SpaOrigins.Split(" , ; ,"));

        [Fact]
        public void Split_of_null_yields_nothing() => Assert.Empty(SpaOrigins.Split(null));

        [Fact]
        public void Split_trims_each_entry_and_does_not_split_on_spaces()
            => Assert.Equal(new[] { "https://a.com", "https://b.com https://c.com" }, SpaOrigins.Split("  https://a.com ;  https://b.com https://c.com "));

        // ---------------- RequireSpaOriginAttribute.OnAuthorization ----------------

        private static AuthorizationFilterContext FilterContext(string method, string? origin, string? csrf, bool registerOrigins = true)
        {
            var services = new ServiceCollection().AddLogging().AddMvcCore().Services;
            if (registerOrigins) services.AddSingleton(new SpaOrigins(new[] { "https://acme.example.com" }));
            var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            http.Request.Method = method;
            if (origin != null) http.Request.Headers.Origin = origin;
            if (csrf != null) http.Request.Headers[RequireSpaOriginAttribute.HeaderName] = csrf;
            return new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>());
        }

        [Theory]
        [InlineData("GET")]
        [InlineData("HEAD")]
        [InlineData("OPTIONS")]
        [InlineData("TRACE")]
        public void OnAuthorization_lets_safe_methods_through_without_any_header_or_origin_list(string method)
        {
            var ctx = FilterContext(method, origin: null, csrf: null, registerOrigins: false);

            new RequireSpaOriginAttribute().OnAuthorization(ctx);

            Assert.Null(ctx.Result);
        }

        [Fact]
        public void OnAuthorization_origin_only_passes_without_the_csrf_header()
        {
            var ctx = FilterContext("POST", "https://acme.example.com", csrf: null);

            new RequireSpaOriginAttribute { OriginOnly = true }.OnAuthorization(ctx);

            Assert.Null(ctx.Result);
        }

        [Fact]
        public void OnAuthorization_origin_only_still_refuses_a_foreign_origin()
        {
            var ctx = FilterContext("POST", "https://evil.com", csrf: "1");

            new RequireSpaOriginAttribute { OriginOnly = true }.OnAuthorization(ctx);

            var result = Assert.IsType<ObjectResult>(ctx.Result);
            Assert.Equal(403, result.StatusCode);
            Assert.Equal(AccountErrorCodes.CsrfFailed, Assert.IsAssignableFrom<ProblemDetails>(result.Value).Extensions[AccountProblems.CodeKey]);
        }

        // ---------------- RequireSpaOriginAttribute.Check ----------------

        private static readonly SpaOrigins Origins = new(new[] { "https://acme.example.com" });

        private static HttpRequest Request(string? origin, params string[] csrf)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            if (origin != null) ctx.Request.Headers.Origin = origin;
            if (csrf.Length > 0) ctx.Request.Headers[RequireSpaOriginAttribute.HeaderName] = csrf;
            return ctx.Request;
        }

        [Fact]
        public void Check_accepts_an_origin_with_surrounding_whitespace()
            => Assert.Null(RequireSpaOriginAttribute.Check(Request(" https://acme.example.com ", "1"), Origins));

        [Fact]
        public void Check_refuses_two_csrf_header_values_even_if_both_are_1()
            => Assert.Equal("missing X-CSRF: 1", RequireSpaOriginAttribute.Check(Request("https://acme.example.com", "1", "1"), Origins));

        [Fact]
        public void Check_origin_only_ignores_a_wrong_csrf_header()
            => Assert.Null(RequireSpaOriginAttribute.Check(Request("https://acme.example.com", "nope"), Origins, originOnly: true));

        [Fact]
        public void Check_refuses_two_origin_values_even_if_the_first_is_allowed()
        {
            var request = Request(null, "1");
            request.Headers.Origin = new[] { "https://acme.example.com", "https://evil.com" };

            Assert.Equal("Origin not allowed", RequireSpaOriginAttribute.Check(request, Origins));
        }
    }
}
