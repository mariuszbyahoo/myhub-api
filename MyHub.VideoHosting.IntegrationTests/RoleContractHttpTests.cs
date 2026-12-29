using System.Net;
using System.Text.Json;
using MyHub.VideoHosting.API.Attributes;
using MyHub.VideoHosting.Contracts.Authorization;
using Hangfire;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // #2 collapsed the single-role contract to ONE source (RoleNames / RoleClaims). This drives the three
    // consuming sites from a SINGLE minted stac and proves they resolve the SAME admin identity through the
    // real stack:
    //   Site 1 (token minting)          — the stac carries the role claim (MintToken uses the same
    //                                      issuer/audience/signature as production JwtGenerator output).
    //   Site 2 (/auth/isAuthenticated)  — driven over REAL HTTP; reports RoleClaims.CanonicalRole.
    //   Site 3 (Hangfire dashboard)     — the REAL HangfireDashboardAuthorizationFilter, run against the
    //                                      booted host's real JwtBearerOptions (the same validation params
    //                                      the mounted dashboard uses). The /hangfire route is intentionally
    //                                      NOT mounted under the Testing environment, so the filter is
    //                                      invoked directly rather than via an HTTP GET /hangfire.
    // Every assertion is anchored on RoleNames — renaming the role in that one constant moves this test and
    // all three sites together (there is no bare "admin" literal here).
    [Collection("app")]
    public class RoleContractHttpTests
    {
        private readonly AppFixture _app;
        public RoleContractHttpTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Admin_stac_resolves_admin_at_all_three_sites()
        {
            var email = $"admin-{Guid.NewGuid():N}@test.local";
            var stac = _app.MintToken(RoleNames.Admin, email); // Site 1: the minted token

            Assert.Equal(RoleNames.Admin, await IsAuthenticatedRoleAsync(stac)); // Site 2 (real HTTP)
            Assert.True(HangfireFilterAuthorizes(stac));                         // Site 3 (real filter)
        }

        [Fact]
        public async Task Subscriber_stac_resolves_non_admin_at_all_three_sites()
        {
            var email = $"sub-{Guid.NewGuid():N}@test.local";
            var stac = _app.MintToken(RoleNames.Subscriber, email);

            Assert.Equal(RoleNames.Subscriber, await IsAuthenticatedRoleAsync(stac)); // Site 2 agrees: not admin
            Assert.False(HangfireFilterAuthorizes(stac));                             // Site 3 agrees: denied
        }

        // Site 2: GET /Auth/isAuthenticated with the stac as a cookie; returns { isAuthenticated, email,
        // userRole } where userRole = RoleClaims.CanonicalRole(principal). clientId is checked case-
        // insensitively against the stac audience.
        private async Task<string?> IsAuthenticatedRoleAsync(string stac)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"/Auth/isAuthenticated?clientId={AppFixture.ClientId}");
            req.Headers.Add("Cookie", $"stac={stac}");
            var res = await _app.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.True(root.GetProperty("isAuthenticated").GetBoolean());
            return root.TryGetProperty("userRole", out var r) ? r.GetString() : null;
        }

        // Site 3: run the ACTUAL HangfireDashboardAuthorizationFilter against a request carrying the stac
        // cookie and the booted host's services, so it validates with the host's real JwtBearerOptions and
        // decides via RoleClaims.IsAdmin — exactly as it would behind the mounted /hangfire dashboard.
        private bool HangfireFilterAuthorizes(string stac)
        {
            var http = new DefaultHttpContext { RequestServices = _app.Services };
            http.Request.Headers["Cookie"] = $"stac={stac}";
            // Hangfire is configured service-based (AddHangfire) under Testing, so the storage lives in DI,
            // not the static JobStorage.Current. The filter never touches storage — it's only here to satisfy
            // the dashboard-context ctor.
            var storage = _app.Services.GetRequiredService<JobStorage>();
            var ctx = new AspNetCoreDashboardContext(storage, new DashboardOptions(), http);
            return new HangfireDashboardAuthorizationFilter().Authorize(ctx);
        }
    }
}
