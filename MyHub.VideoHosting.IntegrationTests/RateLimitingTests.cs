using System.Net;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.API.Composition;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // KAN-182 through the REAL API pipeline: N requests in the window pass the limiter, request N+1 is a 429
    // ProblemDetails with Retry-After, and a different client IP is unaffected. Requests go through TestServer
    // with an explicit RemoteIpAddress (the shared HttpClient has none), so each test owns its buckets; the
    // effective limits are read from the app (AppFixture raises them so the rest of the suite never trips them).
    [Collection("app")]
    public class RateLimitingTests
    {
        private readonly AppFixture _app;
        public RateLimitingTests(AppFixture app) => _app = app;

        private int Limit(string policy) =>
            _app.Services.GetRequiredService<RateLimitSettings>()[policy].PermitLimit;

        [Fact]
        public async Task Authorize_request_over_the_limit_is_429_problem_details_and_another_ip_is_unaffected()
        {
            const string attacker = "203.0.113.10", bystander = "203.0.113.11";
            var limit = Limit(RateLimitingExtensions.AuthAuthorize);

            for (var i = 0; i < limit; i++)
                Assert.NotEqual(429, (await GetAsync("/auth/authorize", attacker)).Response.StatusCode);

            var rejected = await GetAsync("/auth/authorize", attacker);
            await AssertRejectedAsync(rejected);

            Assert.NotEqual(429, (await GetAsync("/auth/authorize", bystander)).Response.StatusCode);
        }

        [Fact]
        public async Task Token_request_over_the_limit_is_429_and_another_ip_is_unaffected()
        {
            const string attacker = "203.0.113.20", bystander = "203.0.113.21";
            var limit = Limit(RateLimitingExtensions.AuthToken);

            for (var i = 0; i < limit; i++)
                Assert.NotEqual(429, (await PostTokenAsync(attacker, AppFixture.ClientId)).Response.StatusCode);

            await AssertRejectedAsync(await PostTokenAsync(attacker, AppFixture.ClientId));
            Assert.NotEqual(429, (await PostTokenAsync(bystander, AppFixture.ClientId)).Response.StatusCode);
        }

        [Fact]
        public async Task Token_buckets_are_per_ip_and_client_id_never_shared_across_ips()
        {
            const string ip = "203.0.113.25";
            var limit = Limit(RateLimitingExtensions.AuthToken);

            for (var i = 0; i < limit; i++)
                await PostTokenAsync(ip, AppFixture.ClientId);
            await AssertRejectedAsync(await PostTokenAsync(ip, AppFixture.ClientId));

            // Same IP, other client_id: its own (sub)bucket. Same client_id, other IP: covered above.
            Assert.NotEqual(429, (await PostTokenAsync(ip, "22222222-2222-2222-2222-222222222222")).Response.StatusCode);
        }

        [Fact]
        public async Task Login_is_limited_per_ip()
        {
            const string attacker = "203.0.113.30", bystander = "203.0.113.31";
            var limit = Limit(RateLimitingExtensions.AccountLogin);

            // The limiter runs before the endpoint, so even requests the CSRF/JSON rules reject spend the budget.
            for (var i = 0; i < limit; i++)
                Assert.NotEqual(429, (await PostEmptyAsync("/account/login", attacker)).Response.StatusCode);

            await AssertRejectedAsync(await PostEmptyAsync("/account/login", attacker));
            Assert.NotEqual(429, (await PostEmptyAsync("/account/login", bystander)).Response.StatusCode);
        }

        [Fact]
        public async Task Clients_behind_the_trusted_proxy_are_partitioned_by_their_forwarded_ip()
        {
            // KAN-183 trusts RFC1918 peers (Traefik on the compose network): the bucket is the X-Forwarded-For
            // client, not the proxy, so one noisy client cannot exhaust the limit for everyone behind Traefik.
            const string proxy = "172.18.0.5";
            var limit = Limit(RateLimitingExtensions.AuthAuthorize);

            for (var i = 0; i < limit; i++)
                await GetAsync("/auth/authorize", proxy, xff: "198.51.100.40");
            await AssertRejectedAsync(await GetAsync("/auth/authorize", proxy, xff: "198.51.100.40"));

            Assert.NotEqual(429, (await GetAsync("/auth/authorize", proxy, xff: "198.51.100.41")).Response.StatusCode);
        }

        [Fact]
        public async Task Spoofed_xff_from_an_untrusted_peer_does_not_escape_its_bucket()
        {
            const string attacker = "203.0.113.40";
            var limit = Limit(RateLimitingExtensions.AuthAuthorize);

            for (var i = 0; i < limit; i++)
                await GetAsync("/auth/authorize", attacker, xff: $"198.51.100.{i % 250}");
            await AssertRejectedAsync(await GetAsync("/auth/authorize", attacker, xff: "198.51.100.251"));
        }

        [Fact]
        public async Task Film_view_reports_are_limited_per_ip()
        {
            // KAN-159: POST /Films/{id}/view is anonymous-reachable, so it gets its own per-IP bucket.
            const string attacker = "203.0.113.50", bystander = "203.0.113.51";
            var limit = Limit(RateLimitingExtensions.FilmView);
            var path = $"/Films/{Guid.NewGuid()}/view";

            for (var i = 0; i < limit; i++)
                Assert.Equal(StatusCodes.Status204NoContent, (await PostEmptyAsync(path, attacker)).Response.StatusCode);

            await AssertRejectedAsync(await PostEmptyAsync(path, attacker));
            Assert.Equal(StatusCodes.Status204NoContent, (await PostEmptyAsync(path, bystander)).Response.StatusCode);
        }

        private Task<HttpContext> PostEmptyAsync(string path, string peer) =>
            _app.Server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Scheme = "https";
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            });

        private static async Task AssertRejectedAsync(HttpContext ctx)
        {
            Assert.Equal(StatusCodes.Status429TooManyRequests, ctx.Response.StatusCode);
            Assert.StartsWith("application/problem+json", ctx.Response.ContentType);

            Assert.True(ctx.Response.Headers.TryGetValue("Retry-After", out var retryAfter), "Retry-After header missing");
            Assert.True(int.TryParse(retryAfter.ToString(), out var seconds) && seconds > 0, $"Retry-After '{retryAfter}' is not a positive integer");

            using var reader = new StreamReader(ctx.Response.Body);
            using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
            Assert.Equal(429, body.RootElement.GetProperty("status").GetInt32());
            Assert.Equal(RateLimitingExtensions.ProblemTitle, body.RootElement.GetProperty("title").GetString());
            Assert.True(body.RootElement.TryGetProperty("traceId", out _));
        }

        private Task<HttpContext> GetAsync(string path, string peer, string? xff = null) =>
            _app.Server.SendAsync(c =>
            {
                c.Request.Method = "GET";
                c.Request.Scheme = "https";
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                if (xff != null) c.Request.Headers["X-Forwarded-For"] = xff;
            });

        private Task<HttpContext> PostTokenAsync(string peer, string clientId) =>
            PostFormAsync("/auth/token", peer,
                $"grant_type=authorization_code&code=not-a-code&redirect_uri=https%3A%2F%2Fspa.test.local%2F&client_id={clientId}&code_verifier=x");

        private Task<HttpContext> PostFormAsync(string path, string peer, string form) =>
            _app.Server.SendAsync(c =>
            {
                var bytes = Encoding.UTF8.GetBytes(form);
                c.Request.Method = "POST";
                c.Request.Scheme = "https";
                c.Request.Path = path;
                c.Request.ContentType = "application/x-www-form-urlencoded";
                c.Request.ContentLength = bytes.Length;
                c.Request.Body = new MemoryStream(bytes);
                c.Request.Headers.Origin = AccountApiCsrf.SpaOrigin;
                c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            });
    }
}
