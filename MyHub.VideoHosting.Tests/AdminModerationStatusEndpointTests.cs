using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    // Integration tests for /api/admin/moderation/* at the REAL HTTP boundary: the admin gate
    // (JwtBearer scheme + AdminPolicy) and the exact JSON shape the admin badge binds to. Self-hosts just
    // the controller with stub services, so no OpenAI/Postgres/Rabbit. Same shape as
    // CollectionsControllerTests.
    //
    // Why the payload shape is pinned here and not only in ModerationSeamTests: the acceptance criterion
    // "never return the key" is a property of what crosses the wire, and the record could grow a field
    // long after the service tests still pass.
    public class AdminModerationStatusEndpointTests
    {
        private const string Route = "/api/admin/moderation/status";
        private const string KeyRoute = "/api/admin/moderation/api-key";

        private enum As { Anonymous, NonAdmin, Admin }

        private static (TestServer server, HttpClient client, StubModeration svc, StubSecrets secrets) Host(As identity)
        {
            var svc = new StubModeration();
            var secrets = new StubSecrets();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(AdminModerationController).Assembly);
                    services.AddSingleton<IContentModerationService>(svc);
                    services.AddSingleton<IInstanceSecretStore>(secrets);
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o =>
                        o.AddPolicy("Admin", p => p.RequireRole("admin")));
                    services.AddAuthentication("Bearer")
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Bearer", o => { });
                    // Communicate the desired identity to the handler via a static flag.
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
            return (server, server.CreateSpaClient(), svc, secrets);
        }

        private static (TestServer server, HttpClient client, StubModeration svc) Host(bool asAdmin)
        {
            var (server, client, svc, _) = Host(asAdmin ? As.Admin : As.Anonymous);
            return (server, client, svc);
        }

        private static async Task<JsonElement> GetJson(HttpClient client)
        {
            var res = await client.GetAsync(Route);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
        }

        private static Task<HttpResponseMessage> PutKey(HttpClient client, string? apiKey) =>
            client.PutAsJsonAsync(KeyRoute, new { apiKey });

        // ── the admin gate ───────────────────────────────────────────────────────────

        [Fact]
        public async Task Anonymous_cannot_read_the_moderation_status()
        {
            var (server, client, _) = Host(asAdmin: false);
            using (server)
            {
                var res = await client.GetAsync(Route);
                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            }
        }

        [Fact]
        public async Task Anonymous_cannot_write_or_clear_the_api_key()
        {
            var (server, client, _, secrets) = Host(As.Anonymous);
            using (server)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await PutKey(client, "sk-attacker")).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync(KeyRoute)).StatusCode);
                Assert.Empty(secrets.Stored); // and nothing was written on the way to the 401
            }
        }

        [Fact]
        public async Task A_signed_in_non_admin_cannot_write_or_clear_the_api_key()
        {
            // The gate that actually matters day to day: every logged-in subscriber holds a valid bearer
            // token, so authentication alone must not be enough to reach the client's OpenAI billing.
            var (server, client, _, secrets) = Host(As.NonAdmin);
            using (server)
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await PutKey(client, "sk-attacker")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(KeyRoute)).StatusCode);
                Assert.Empty(secrets.Stored);
            }
        }

        // ── the two states the badge renders ─────────────────────────────────────────

        [Fact]
        public async Task Admin_sees_configured_true_when_a_key_is_wired()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.Status = new ModerationStatus(ModerationStatus.Active, null, "omni-moderation-latest");

                var json = await GetJson(client);

                Assert.True(json.GetProperty("configured").GetBoolean());
                Assert.Equal(JsonValueKind.Null, json.GetProperty("reason").ValueKind);
                Assert.Equal(ModerationStatus.Active, json.GetProperty("status").GetString());
            }
        }

        [Fact]
        public async Task Admin_sees_configured_false_and_a_reason_code_when_no_key_is_wired()
        {
            var (server, client, svc) = Host(asAdmin: true);
            using (server)
            {
                svc.Status = new ModerationStatus(
                    ModerationStatus.Inactive, ModerationStatus.ReasonNoKey, "omni-moderation-latest");

                var json = await GetJson(client);

                Assert.False(json.GetProperty("configured").GetBoolean());
                Assert.Equal(ModerationStatus.ReasonNoKey, json.GetProperty("reason").GetString());
            }
        }

        // ── the secret never crosses the wire ────────────────────────────────────────

        [Fact]
        public async Task The_payload_carries_exactly_four_fields_and_no_key_material()
        {
            // Pinning the WHOLE property set, rather than asserting "no key" against one sample value,
            // is what actually fails if someone later adds a key/prefix/length field to the record.
            var (server, client, _) = Host(asAdmin: true);
            using (server)
            {
                var json = await GetJson(client);

                var names = json.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { "configured", "model", "reason", "status" }, names);
            }
        }

        [Fact]
        public async Task Neither_write_endpoint_echoes_the_key_back()
        {
            // The write path is where an "echo what you saved" convenience would most plausibly be added.
            const string secret = "sk-super-secret-client-key";
            var (server, client, _, _) = Host(As.Admin);
            using (server)
            {
                var put = await PutKey(client, secret);
                var putBody = await put.Content.ReadAsStringAsync();
                var del = await client.DeleteAsync(KeyRoute);
                var delBody = await del.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
                Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
                Assert.Empty(putBody); // 204: no body at all, so nothing to leak
                Assert.Empty(delBody);
                Assert.DoesNotContain(secret.Substring(0, 8), putBody);
                Assert.DoesNotContain(secret.Substring(0, 8), delBody);
            }
        }

        // ── writing the key ─────────────────────────────────────────────────────────

        [Fact]
        public async Task An_accepted_key_is_probed_then_stored_and_the_status_cache_is_dropped()
        {
            var (server, client, svc, secrets) = Host(As.Admin);
            using (server)
            {
                svc.ProbeResult = new ModerationStatus(ModerationStatus.Active, null, "omni-moderation-latest");

                var res = await PutKey(client, "sk-good-key");

                Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
                Assert.Equal("sk-good-key", svc.ProbedKey);                                  // validated live
                Assert.Equal("sk-good-key", secrets.Stored[InstanceSecretNames.OpenAIApiKey]); // then persisted
                Assert.True(svc.CacheInvalidated); // else the badge reports the OLD key for the TTL
            }
        }

        [Fact]
        public async Task A_key_the_provider_rejects_is_not_stored()
        {
            // Otherwise the badge goes green on save and red on the next poll, and the admin has no idea
            // which of the two is telling the truth.
            var (server, client, svc, secrets) = Host(As.Admin);
            using (server)
            {
                svc.ProbeResult = new ModerationStatus(
                    ModerationStatus.Inactive, ModerationStatus.ReasonKeyRejected, "omni-moderation-latest");

                var res = await PutKey(client, "sk-typo");

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Equal("key-rejected", await CodeOf(res));
                Assert.Empty(secrets.Stored);
            }
        }

        [Fact]
        public async Task An_unverifiable_key_is_not_stored_while_the_provider_is_unreachable()
        {
            var (server, client, svc, secrets) = Host(As.Admin);
            using (server)
            {
                svc.ProbeResult = new ModerationStatus(
                    ModerationStatus.Inactive, ModerationStatus.ReasonUnreachable, "omni-moderation-latest");

                var res = await PutKey(client, "sk-unverified");

                Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
                Assert.Equal("provider-unreachable", await CodeOf(res));
                Assert.Empty(secrets.Stored);
            }
        }

        [Fact]
        public async Task A_blank_key_is_rejected_without_calling_the_provider()
        {
            var (server, client, svc, secrets) = Host(As.Admin);
            using (server)
            {
                var res = await PutKey(client, "   ");

                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Equal("api-key-required", await CodeOf(res));
                Assert.Null(svc.ProbedKey);
                Assert.Empty(secrets.Stored);
            }
        }

        [Fact]
        public async Task The_stored_key_is_trimmed_before_it_is_probed()
        {
            // Pasting from a dashboard drags in a trailing newline, which would 401 against the provider
            // and read to the admin as "my perfectly good key was rejected".
            var (server, client, svc, secrets) = Host(As.Admin);
            using (server)
            {
                await PutKey(client, "  sk-good-key\n");

                Assert.Equal("sk-good-key", svc.ProbedKey);
                Assert.Equal("sk-good-key", secrets.Stored[InstanceSecretNames.OpenAIApiKey]);
            }
        }

        [Fact]
        public async Task The_write_is_audited_with_the_calling_admins_user_id()
        {
            var (server, client, _, secrets) = Host(As.Admin);
            using (server)
            {
                await PutKey(client, "sk-good-key");

                Assert.Equal(TestAuthHandler.AdminUserId, secrets.LastWrittenBy);
            }
        }

        // ── clearing the key ────────────────────────────────────────────────────────

        [Fact]
        public async Task Delete_clears_the_stored_key_and_is_idempotent()
        {
            var (server, client, svc, secrets) = Host(As.Admin);
            using (server)
            {
                await PutKey(client, "sk-good-key");
                svc.CacheInvalidated = false;

                Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(KeyRoute)).StatusCode);
                Assert.Empty(secrets.Stored);
                Assert.True(svc.CacheInvalidated);

                // Again, with nothing stored: still 204, so the panel's "clear" button is safe to retry.
                Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(KeyRoute)).StatusCode);
            }
        }

        private static async Task<string?> CodeOf(HttpResponseMessage res)
        {
            var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            return json.TryGetProperty("code", out var code) ? code.GetString() : null;
        }

        private sealed class StubModeration : IContentModerationService
        {
            public ModerationStatus Status = new(ModerationStatus.Active, null, "omni-moderation-latest");
            public ModerationStatus ProbeResult = new(ModerationStatus.Active, null, "omni-moderation-latest");
            public string? ProbedKey;
            public bool CacheInvalidated;

            public Task<ModerationResult> CheckAsync(string content, CancellationToken ct = default)
                => Task.FromResult(new ModerationResult(true, Array.Empty<string>()));

            public Task<ModerationStatus> GetStatusAsync(CancellationToken ct = default)
                => Task.FromResult(Status);

            public Task<ModerationStatus> ProbeKeyAsync(string apiKey, CancellationToken ct = default)
            {
                ProbedKey = apiKey;
                return Task.FromResult(ProbeResult);
            }

            public void InvalidateStatusCache() => CacheInvalidated = true;
        }

        private sealed class StubSecrets : IInstanceSecretStore
        {
            public readonly Dictionary<string, string> Stored = new();
            public string? LastWrittenBy;

            public Task<string?> GetAsync(string name, CancellationToken ct = default)
                => Task.FromResult(Stored.TryGetValue(name, out var v) ? v : null);

            public Task SetAsync(string name, string value, string? updatedByUserId, CancellationToken ct = default)
            {
                Stored[name] = value;
                LastWrittenBy = updatedByUserId;
                return Task.CompletedTask;
            }

            public Task<bool> DeleteAsync(string name, CancellationToken ct = default)
                => Task.FromResult(Stored.Remove(name));
        }

        // Authenticates as admin, as a signed-in non-admin, or as no one, per the static flag set at host
        // build time.
        private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
        {
            public const string AdminUserId = "admin-user-id";
            public static As Identity;

            public TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
                : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (Identity == As.Anonymous) return Task.FromResult(AuthenticateResult.NoResult());

                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, AdminUserId) };
                if (Identity == As.Admin) claims.Add(new Claim(ClaimTypes.Role, "admin"));

                var identity = new ClaimsIdentity(claims, "Test");
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), "Bearer");
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }
    }
}
