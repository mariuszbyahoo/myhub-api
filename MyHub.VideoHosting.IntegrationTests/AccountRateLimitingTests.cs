using System.Net;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// Test-only /account endpoint shaped like the RR-API-13 login handler: the per-IP <c>AccountLogin</c> policy on
    /// the action, the per-email permit taken first thing in the handler (before any lookup), then an account lookup
    /// whose result never changes the answer. Loaded as an application part by AppFixture.
    /// </summary>
    [Route("account/__ratelimit-probe")]
    public sealed class AccountRateLimitProbeController : AccountApiControllerBase
    {
        public sealed record LoginProbeRequest(string? Email);

        private readonly AccountKeyRateLimiter _limiter;
        private readonly UserManager<MyHubUser> _users;

        public AccountRateLimitProbeController(AccountKeyRateLimiter limiter, UserManager<MyHubUser> users)
        {
            _limiter = limiter;
            _users = users;
        }

        [HttpPost("login")]
        [EnableRateLimiting(RateLimitingExtensions.AccountLogin)]
        public async Task<IActionResult> Login([FromBody] LoginProbeRequest request)
        {
            if (!_limiter.TryAcquireForEmail(RateLimitingExtensions.AccountLoginPerEmail, request.Email, out var retryAfter))
                return RateLimited(retryAfter);

            _ = await _users.FindByEmailAsync(request.Email ?? string.Empty);
            return AccountProblem(StatusCodes.Status401Unauthorized, AccountErrorCodes.InvalidCredentials);
        }

        [HttpGet("session")]
        [EnableRateLimiting(RateLimitingExtensions.AccountSession)]
        public IActionResult Session() => Ok(new { authenticated = false });
    }

    /// <summary>
    /// KAN-233 (RR-API-12) acceptance through the real pipeline (account API app): the per-IP /account policies, the
    /// per-email limiter across several trusted-proxy client IPs, no enumeration through the limiter, and the 429
    /// shape (ProblemDetails <c>rate_limited</c> + <c>Retry-After</c>). Every test owns its client IPs and emails;
    /// the effective limits are read from the app (AppFixture raises them for the rest of the suite).
    /// </summary>
    [Collection("app")]
    public class AccountRateLimitingTests
    {
        private const string LoginPath = "/account/__ratelimit-probe/login";
        private const string SessionPath = "/account/__ratelimit-probe/session";
        // KAN-183: RFC1918 peers are trusted proxies (Traefik); the client IP is their X-Forwarded-For hop.
        private const string TrustedProxy = "172.18.0.5";

        private readonly AppFixture _app;
        public AccountRateLimitingTests(AppFixture app) => _app = app;

        private int Limit(string policy) =>
            _app.AccountApiServices.GetRequiredService<RateLimitSettings>()[policy].PermitLimit;

        private static string NewEmail() => $"rl-{Guid.NewGuid():N}@test.local";

        [Fact]
        public async Task Login_over_the_ip_limit_is_429_rate_limited_and_another_ip_is_unaffected()
        {
            const string attacker = "203.0.113.110", bystander = "203.0.113.111";
            var limit = Limit(RateLimitingExtensions.AccountLogin);

            // A fresh email each time, so only the IP bucket can trip.
            for (var i = 0; i < limit; i++)
                Assert.Equal(StatusCodes.Status401Unauthorized, (await PostLoginAsync(attacker, NewEmail())).Response.StatusCode);

            await AssertRateLimitedAsync(await PostLoginAsync(attacker, NewEmail()));
            Assert.Equal(StatusCodes.Status401Unauthorized, (await PostLoginAsync(bystander, NewEmail())).Response.StatusCode);
        }

        [Fact]
        public async Task Session_get_is_limited_per_ip()
        {
            const string attacker = "203.0.113.112";
            var limit = Limit(RateLimitingExtensions.AccountSession);

            for (var i = 0; i < limit; i++)
                Assert.Equal(StatusCodes.Status200OK, (await GetAsync(SessionPath, attacker)).Response.StatusCode);

            await AssertRateLimitedAsync(await GetAsync(SessionPath, attacker));
        }

        [Fact]
        public async Task Per_email_limit_is_429_across_three_trusted_proxy_client_ips()
        {
            var clients = new[] { "198.51.100.120", "198.51.100.121", "198.51.100.122" };
            var email = NewEmail();
            var limit = Limit(RateLimitingExtensions.AccountLoginPerEmail);
            // The attempts are spread so that no single client IP reaches its own AccountLogin limit.
            Assert.True((limit + 1 + clients.Length - 1) / clients.Length < Limit(RateLimitingExtensions.AccountLogin));

            for (var i = 0; i < limit; i++)
                Assert.Equal(StatusCodes.Status401Unauthorized,
                    (await PostLoginAsync(TrustedProxy, email, xff: clients[i % clients.Length])).Response.StatusCode);

            // Over the email limit from a client IP that is itself far from its IP limit — and with a case/whitespace
            // variant of the address: the key is the normalized input.
            await AssertRateLimitedAsync(await PostLoginAsync(TrustedProxy, $"  {email.ToUpperInvariant()} ", xff: clients[limit % clients.Length]));

            // The same client IP with another email still passes: it is the email bucket that tripped, not the IP.
            Assert.Equal(StatusCodes.Status401Unauthorized,
                (await PostLoginAsync(TrustedProxy, NewEmail(), xff: clients[0])).Response.StatusCode);
        }

        [Fact]
        public async Task Per_email_limiter_behaves_identically_for_existing_and_non_existing_emails()
        {
            var existing = await SeedUserAsync();
            var missing = NewEmail();

            var existingRun = await ExhaustEmailAsync(existing, "198.51.100.130", "198.51.100.131", "198.51.100.132");
            var missingRun = await ExhaustEmailAsync(missing, "198.51.100.133", "198.51.100.134", "198.51.100.135");

            Assert.Equal(existingRun.Statuses, missingRun.Statuses);
            Assert.Equal(existingRun.RejectionBody, missingRun.RejectionBody);
            Assert.Equal(existingRun.RetryAfterPresent, missingRun.RetryAfterPresent);
            Assert.True(existingRun.RetryAfterPresent);
        }

        // Sends limit+1 logins for one email over three client IPs; returns the status sequence and the rejection
        // body with its per-request members (traceId, retryAfter) removed.
        private async Task<(int[] Statuses, string RejectionBody, bool RetryAfterPresent)> ExhaustEmailAsync(string email, params string[] clients)
        {
            var limit = Limit(RateLimitingExtensions.AccountLoginPerEmail);
            var statuses = new List<int>();
            HttpContext? last = null;
            for (var i = 0; i <= limit; i++)
            {
                last = await PostLoginAsync(TrustedProxy, email, xff: clients[i % clients.Length]);
                statuses.Add(last.Response.StatusCode);
            }

            using var reader = new StreamReader(last!.Response.Body);
            using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
            var stable = body.RootElement.EnumerateObject()
                .Where(p => p.Name is not ("traceId" or "retryAfter"))
                .Select(p => $"{p.Name}={p.Value.GetRawText()}");
            return (statuses.ToArray(), string.Join("|", stable), last.Response.Headers.ContainsKey("Retry-After"));
        }

        private async Task<string> SeedUserAsync()
        {
            var email = NewEmail();
            using var scope = _app.AccountApiServices.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            Assert.True((await users.CreateAsync(new MyHubUser { UserName = email, Email = email, EmailConfirmed = true }, "RateLimit!2026")).Succeeded);
            return email;
        }

        private static async Task AssertRateLimitedAsync(HttpContext ctx)
        {
            Assert.Equal(StatusCodes.Status429TooManyRequests, ctx.Response.StatusCode);
            Assert.StartsWith("application/problem+json", ctx.Response.ContentType);
            Assert.Equal("no-store", ctx.Response.Headers.CacheControl.ToString());

            Assert.True(ctx.Response.Headers.TryGetValue("Retry-After", out var retryAfter), "Retry-After header missing");
            Assert.True(int.TryParse(retryAfter.ToString(), out var seconds) && seconds > 0, $"Retry-After '{retryAfter}' is not a positive integer");

            using var reader = new StreamReader(ctx.Response.Body);
            using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
            Assert.Equal(429, body.RootElement.GetProperty("status").GetInt32());
            Assert.Equal(AccountErrorCodes.RateLimited, body.RootElement.GetProperty("code").GetString());
            Assert.True(body.RootElement.TryGetProperty("traceId", out _));
        }

        private Task<HttpContext> PostLoginAsync(string peer, string email, string? xff = null) =>
            _app.AccountApiServer.SendAsync(c =>
            {
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { email, password = "wrong" }));
                c.Request.Method = "POST";
                c.Request.Scheme = "https";
                c.Request.Path = LoginPath;
                c.Request.ContentType = "application/json";
                c.Request.ContentLength = bytes.Length;
                c.Request.Body = new MemoryStream(bytes);
                c.Request.Headers.Origin = AccountApiCsrf.SpaOrigin;
                c.Request.Headers[RequireSpaOriginAttribute.HeaderName] = RequireSpaOriginAttribute.HeaderValue;
                c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                if (xff != null) c.Request.Headers["X-Forwarded-For"] = xff;
            });

        private Task<HttpContext> GetAsync(string path, string peer) =>
            _app.AccountApiServer.SendAsync(c =>
            {
                c.Request.Method = "GET";
                c.Request.Scheme = "https";
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            });
    }
}
