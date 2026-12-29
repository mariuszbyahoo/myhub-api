using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    // KAN-150: /Error at the REAL HTTP boundary. GET used to hand every stored client error log to an
    // anonymous caller and POST was an anonymous write into the DB; both are now JwtBearer + AdminPolicy.
    // Self-hosts just the controller with a stub service (same shape as AdminModerationStatusEndpointTests),
    // so the assertions are about the gate and what crosses the wire, not about Postgres.
    public class ErrorControllerAuthTests
    {
        private const string Route = "/Error";
        private const string StoredLog = "TypeError at Player.js:42 code=secret-login-code";

        private enum As { Anonymous, NonAdmin, Admin }

        private static (TestServer server, HttpClient client, StubErrorLogs svc) Host(As identity)
        {
            var svc = new StubErrorLogs();
            svc.Logs.Add(new ErrorLogDto(StoredLog));
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(ErrorController).Assembly);
                    services.AddSingleton<IErrorLogsService>(svc);
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o =>
                        o.AddPolicy("Admin", p => p.RequireRole("admin")));
                    services.AddAuthentication("Bearer")
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Bearer", o => { });
                    TestAuthHandler.Identity = identity;
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            var server = new TestServer(builder);
            return (server, server.CreateSpaClient(), svc);
        }

        private static Task<HttpResponseMessage> Post(HttpClient client, string log) =>
            client.PostAsJsonAsync(Route, new { log });

        // ── GET: the listing ─────────────────────────────────────────────────────────

        [Fact]
        public async Task Anonymous_get_is_401_and_carries_no_stored_log()
        {
            var (server, client, _) = Host(As.Anonymous);
            using (server)
            {
                var res = await client.GetAsync(Route);

                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
                Assert.DoesNotContain("secret-login-code", await res.Content.ReadAsStringAsync());
            }
        }

        [Fact]
        public async Task A_signed_in_non_admin_get_is_403_and_carries_no_stored_log()
        {
            // Every subscriber holds a valid bearer token, so authentication alone must not be enough.
            var (server, client, _) = Host(As.NonAdmin);
            using (server)
            {
                var res = await client.GetAsync(Route);

                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                Assert.DoesNotContain("secret-login-code", await res.Content.ReadAsStringAsync());
            }
        }

        [Fact]
        public async Task Admin_get_returns_the_stored_logs_as_an_array()
        {
            // Also pins the missing-await fix: before it, Ok() serialized the Task, not the list.
            var (server, client, _) = Host(As.Admin);
            using (server)
            {
                var res = await client.GetAsync(Route);

                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal(JsonValueKind.Array, json.ValueKind);
                Assert.Equal(StoredLog, json.EnumerateArray().Single().GetProperty("log").GetString());
            }
        }

        // ── POST: the write ──────────────────────────────────────────────────────────

        [Fact]
        public async Task Anonymous_post_is_401_and_nothing_is_stored()
        {
            var (server, client, svc) = Host(As.Anonymous);
            using (server)
            {
                var res = await Post(client, "spam");

                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
                Assert.Empty(svc.Added);
            }
        }

        [Fact]
        public async Task A_signed_in_non_admin_post_is_403_and_nothing_is_stored()
        {
            var (server, client, svc) = Host(As.NonAdmin);
            using (server)
            {
                var res = await Post(client, "spam");

                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                Assert.Empty(svc.Added);
            }
        }

        [Fact]
        public async Task Admin_post_stores_the_log_and_returns_201()
        {
            var (server, client, svc) = Host(As.Admin);
            using (server)
            {
                var res = await Post(client, "client boom");

                Assert.Equal(HttpStatusCode.Created, res.StatusCode);
                Assert.Equal(new[] { "client boom" }, svc.Added);
            }
        }

        private sealed class StubErrorLogs : IErrorLogsService
        {
            public readonly List<ErrorLogDto> Logs = new();
            public readonly List<string> Added = new();

            public Task<ErrorLogDto> AddNewLog(string errorLog)
            {
                Added.Add(errorLog);
                return Task.FromResult(new ErrorLogDto(errorLog));
            }

            public Task<IEnumerable<ErrorLogDto>> GetErrorLogs()
                => Task.FromResult<IEnumerable<ErrorLogDto>>(Logs.ToList());
        }

        private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public static As Identity;

            public TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (Identity == As.Anonymous) return Task.FromResult(AuthenticateResult.NoResult());

                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "user-id") };
                if (Identity == As.Admin) claims.Add(new Claim(ClaimTypes.Role, "admin"));

                var identity = new ClaimsIdentity(claims, "Test");
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), "Bearer");
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }
    }
}
