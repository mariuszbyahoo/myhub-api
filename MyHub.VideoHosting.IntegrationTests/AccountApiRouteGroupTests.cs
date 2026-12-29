using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.API.Auth.AccountApi;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>Headers a legitimate SPA fetch to a CSRF-protected endpoint carries (design §2.3).</summary>
    public static class AccountApiCsrf
    {
        /// <summary>The fixture's ClientUrl.</summary>
        public const string SpaOrigin = "https://spa.test.local";

        public static HttpRequestMessage AddSpaHeaders(HttpRequestMessage request, string origin = SpaOrigin)
        {
            request.Headers.Add("Origin", origin);
            request.Headers.Add(RequireSpaOriginAttribute.HeaderName, RequireSpaOriginAttribute.HeaderValue);
            return request;
        }
    }

    /// <summary>
    /// Test-only member of the /account route group (RR-API-11). The real endpoints arrive in RR-API-13..17; this
    /// probe exercises the group's shared rules on their behalf. Loaded as an application part by AppFixture.
    /// </summary>
    [Route("account/__probe")]
    public sealed class AccountApiProbeController : AccountApiControllerBase
    {
        public sealed record ProbeRequest(string? Value);

        [HttpGet]
        public IActionResult Get() => Ok(new { ok = true });

        [HttpPost]
        public IActionResult Post([FromBody] ProbeRequest request) => Ok(new { echo = request.Value });

        [HttpPost("password-policy")]
        public IActionResult PasswordPolicy([FromBody] ProbeRequest _) => AccountProblems.PasswordPolicyFailed(HttpContext, new[]
        {
            new IdentityError { Code = "PasswordTooShort", Description = "too short" },
            new IdentityError { Code = "PasswordRequiresDigit", Description = "needs a digit" },
        });
    }

    /// <summary>
    /// RR-API-11 acceptance (design §2.10 "CSRF / CORS"): the /account route group's CSRF layers,
    /// JSON-only rule, no-store, ProblemDetails shape and the tightened CORS policy.
    /// </summary>
    [Collection("app")]
    public class AccountApiRouteGroupTests
    {
        private const string Probe = "/account/__probe";
        private readonly AppFixture _app;
        public AccountApiRouteGroupTests(AppFixture app) => _app = app;

        private static HttpRequestMessage JsonPost(string path, string json = "{\"value\":\"hi\"}")
            => new(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        // ---------------- CSRF layers ----------------

        [Fact]
        public async Task Allowed_origin_with_csrf_header_and_json_passes()
        {
            using var client = _app.CreateAccountApiClient();
            var res = await client.SendAsync(AccountApiCsrf.AddSpaHeaders(JsonPost(Probe)));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("hi", JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("echo").GetString());
        }

        [Fact]
        public async Task Missing_origin_is_403_csrf_failed()
        {
            using var client = _app.CreateAccountApiClient();
            var req = JsonPost(Probe);
            req.Headers.Add(RequireSpaOriginAttribute.HeaderName, "1");

            await AssertProblem(await client.SendAsync(req), HttpStatusCode.Forbidden, AccountErrorCodes.CsrfFailed);
        }

        [Theory]
        [InlineData("https://evil.example")]
        [InlineData("https://evil.spa.test.local")]   // same-site sibling subdomain
        [InlineData("https://test.local")]            // the parent domain
        [InlineData("http://spa.test.local")]         // scheme downgrade
        [InlineData("https://spa.test.local:8443")]   // other port
        [InlineData("null")]                          // opaque origin (sandboxed iframe, file://)
        public async Task Foreign_origin_is_403_csrf_failed(string origin)
        {
            using var client = _app.CreateAccountApiClient();
            var res = await client.SendAsync(AccountApiCsrf.AddSpaHeaders(JsonPost(Probe), origin));

            await AssertProblem(res, HttpStatusCode.Forbidden, AccountErrorCodes.CsrfFailed);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("0")]
        [InlineData("true")]
        public async Task Missing_or_wrong_csrf_header_is_403(string? value)
        {
            using var client = _app.CreateAccountApiClient();
            var req = JsonPost(Probe);
            req.Headers.Add("Origin", AccountApiCsrf.SpaOrigin);
            if (value != null) req.Headers.Add(RequireSpaOriginAttribute.HeaderName, value);

            await AssertProblem(await client.SendAsync(req), HttpStatusCode.Forbidden, AccountErrorCodes.CsrfFailed);
        }

        [Theory]
        [InlineData("application/x-www-form-urlencoded", "value=hi")]
        [InlineData("multipart/form-data; boundary=x", "--x--")]
        [InlineData("text/plain", "{\"value\":\"hi\"}")]
        public async Task Non_json_body_is_415(string contentType, string body)
        {
            using var client = _app.CreateAccountApiClient();
            var req = new HttpRequestMessage(HttpMethod.Post, Probe) { Content = new StringContent(body, Encoding.UTF8) };
            req.Content.Headers.Remove("Content-Type");
            req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            AccountApiCsrf.AddSpaHeaders(req);

            await AssertProblem(await client.SendAsync(req), HttpStatusCode.UnsupportedMediaType, AccountErrorCodes.UnsupportedMediaType);
        }

        [Fact]
        public async Task Get_needs_no_csrf_header_or_origin()
        {
            using var client = _app.CreateAccountApiClient();
            var res = await client.GetAsync(Probe);

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // ---------------- no-store + ProblemDetails ----------------

        [Fact]
        public async Task Every_account_response_is_no_store()
        {
            using var client = _app.CreateAccountApiClient();
            var ok = await client.GetAsync(Probe);
            var forbidden = await client.SendAsync(JsonPost(Probe));
            var notFound = await client.GetAsync("/account/does-not-exist");

            foreach (var res in new[] { ok, forbidden, notFound })
                Assert.True(res.Headers.CacheControl?.NoStore, $"{(int)res.StatusCode} lacks Cache-Control: no-store");
        }

        [Fact]
        public async Task Unknown_account_route_is_a_404_problem_with_a_code()
        {
            using var client = _app.CreateAccountApiClient();
            await AssertProblem(await client.GetAsync("/account/does-not-exist"), HttpStatusCode.NotFound, AccountErrorCodes.NotFound);
        }

        [Fact]
        public async Task Problems_outside_account_carry_no_code()
        {
            // AddProblemDetails() is app-wide; the `code` hook is /account-only.
            var res = await _app.Client.GetAsync("/Films/not-a-guid/does-not-exist");
            if (res.Content.Headers.ContentType?.MediaType == "application/problem+json")
                Assert.False(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.TryGetProperty("code", out _));
            Assert.False(res.Headers.CacheControl?.NoStore ?? false);
        }

        [Fact]
        public async Task Password_policy_codes_pass_through_in_errors_password()
        {
            using var client = _app.CreateAccountApiClient();
            var res = await client.SendAsync(AccountApiCsrf.AddSpaHeaders(JsonPost(Probe + "/password-policy")));

            var body = await AssertProblem(res, HttpStatusCode.BadRequest, AccountErrorCodes.ValidationFailed);
            var codes = body.GetProperty("errors").GetProperty("password").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Equal(new[] { "PasswordTooShort", "PasswordRequiresDigit" }, codes);
        }

        [Fact]
        public async Task Malformed_json_is_400_with_a_code()
        {
            using var client = _app.CreateAccountApiClient();
            var res = await client.SendAsync(AccountApiCsrf.AddSpaHeaders(JsonPost(Probe, "{not json")));

            await AssertProblem(res, HttpStatusCode.BadRequest, AccountErrorCodes.ValidationFailed);
        }

        // ---------------- POST /auth/logout ----------------

        [Fact]
        public async Task Auth_logout_without_csrf_headers_is_403_and_signs_nothing_out()
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/auth/logout");
            req.Headers.Add("Cookie", ".AspNetCore.Identity.Application=stale");
            var res = await _app.CreateRawClient().SendAsync(req);

            await AssertProblem(res, HttpStatusCode.Forbidden, AccountErrorCodes.CsrfFailed);
            Assert.False(res.Headers.TryGetValues("Set-Cookie", out _));
        }

        [Fact]
        public async Task Auth_logout_from_a_sibling_origin_is_403()
        {
            var req = AccountApiCsrf.AddSpaHeaders(new HttpRequestMessage(HttpMethod.Post, "/auth/logout"), "https://evil.spa.test.local");
            await AssertProblem(await _app.Client.SendAsync(req), HttpStatusCode.Forbidden, AccountErrorCodes.CsrfFailed);
        }

        // ---------------- CORS ----------------

        [Fact]
        public async Task Preflight_from_a_foreign_origin_gets_no_allow_origin()
        {
            var res = await _app.Client.SendAsync(Preflight("https://evil.example", "POST", "content-type,x-csrf"));
            Assert.False(res.Headers.Contains("Access-Control-Allow-Origin"));
        }

        [Fact]
        public async Task Preflight_from_a_sibling_subdomain_gets_no_allow_origin()
        {
            var res = await _app.Client.SendAsync(Preflight("https://evil.spa.test.local", "POST", "content-type,x-csrf"));
            Assert.False(res.Headers.Contains("Access-Control-Allow-Origin"));
        }

        [Theory]
        [InlineData("POST")]
        [InlineData("PUT")]
        [InlineData("PATCH")]   // used by both SPAs (FilmEditor, PagesAdmin)
        [InlineData("DELETE")]
        public async Task Preflight_from_the_spa_allows_credentials_csrf_header_and_caches_10_min(string method)
        {
            var res = await _app.Client.SendAsync(Preflight(AccountApiCsrf.SpaOrigin, method, "content-type,x-csrf"));

            Assert.Equal(AccountApiCsrf.SpaOrigin, Single(res, "Access-Control-Allow-Origin"));
            Assert.Equal("true", Single(res, "Access-Control-Allow-Credentials"));
            Assert.Contains(method, Single(res, "Access-Control-Allow-Methods"));
            Assert.Contains("x-csrf", Single(res, "Access-Control-Allow-Headers"), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("600", Single(res, "Access-Control-Max-Age"));
        }

        [Fact]
        public async Task Preflight_with_an_unlisted_header_is_not_granted_it()
        {
            var res = await _app.Client.SendAsync(Preflight(AccountApiCsrf.SpaOrigin, "POST", "content-type,x-evil"));

            var granted = res.Headers.TryGetValues("Access-Control-Allow-Headers", out var v) ? string.Join(",", v) : string.Empty;
            Assert.DoesNotContain("x-evil", granted, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Simple_get_from_the_spa_still_gets_credentialed_cors()
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/health/live");
            req.Headers.Add("Origin", AccountApiCsrf.SpaOrigin);
            var res = await _app.Client.SendAsync(req);

            Assert.Equal(AccountApiCsrf.SpaOrigin, Single(res, "Access-Control-Allow-Origin"));
            Assert.Equal("true", Single(res, "Access-Control-Allow-Credentials"));
        }

        private static HttpRequestMessage Preflight(string origin, string method, string headers)
        {
            var req = new HttpRequestMessage(HttpMethod.Options, Probe);
            req.Headers.Add("Origin", origin);
            req.Headers.Add("Access-Control-Request-Method", method);
            req.Headers.Add("Access-Control-Request-Headers", headers);
            return req;
        }

        private static string Single(HttpResponseMessage res, string header)
            => Assert.Single(res.Headers.TryGetValues(header, out var v) ? v : Array.Empty<string>());

        private static async Task<JsonElement> AssertProblem(HttpResponseMessage res, HttpStatusCode status, string code)
        {
            Assert.Equal(status, res.StatusCode);
            Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
            var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal((int)status, body.GetProperty("status").GetInt32());
            Assert.Equal(code, body.GetProperty("code").GetString());
            Assert.False(string.IsNullOrEmpty(body.GetProperty("type").GetString()));
            Assert.False(string.IsNullOrEmpty(body.GetProperty("title").GetString()));
            Assert.False(string.IsNullOrEmpty(body.GetProperty("traceId").GetString()));
            return body;
        }
    }
}
