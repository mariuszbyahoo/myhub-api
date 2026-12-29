using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    // HTTP-boundary coverage for the MyHubSettings singleton + ISettingsService through the real host:
    // admin-gated GET/PUT, get-or-create defaults, runtime cache-invalidate (Update reflects immediately),
    // and the DB-level singleton (only one row ever).
    [Collection("app")]
    public class SettingsTests
    {
        private readonly AppFixture _app;
        public SettingsTests(AppFixture app) => _app = app;

        private HttpRequestMessage Req(HttpMethod method, string path, string token, string? json = null)
        {
            var r = new HttpRequestMessage(method, path);
            if (json != null) r.Content = new StringContent(json, Encoding.UTF8, "application/json");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return r;
        }

        private static bool Calendly(string body) =>
            JsonDocument.Parse(body).RootElement.GetProperty("calendlyEnabled").GetBoolean();

        [Fact]
        public async Task Get_returns_defaults_with_no_row()
        {
            // The singleton row + its process-wide cache persist across the "app" collection — reset both to
            // exercise the true no-row get-or-create path.
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.MyHubSettings.RemoveRange(db.MyHubSettings);
                await db.SaveChangesAsync();
                scope.ServiceProvider.GetRequiredService<IMemoryCache>().Remove(SettingsService.CacheKey);
            }

            var res = await _app.Client.SendAsync(Req(HttpMethod.Get, "/Settings", _app.MintAdminToken()));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.False(Calendly(await res.Content.ReadAsStringAsync())); // default: CalendlyEnabled=false
        }

        [Fact]
        public async Task Update_persists_and_a_later_get_reflects_it_immediately()
        {
            var admin = _app.MintAdminToken();

            var put = await _app.Client.SendAsync(Req(HttpMethod.Put, "/Settings", admin, "{\"calendlyEnabled\":true}"));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.True(Calendly(await put.Content.ReadAsStringAsync())); // PUT echoes the persisted model

            var get = await _app.Client.SendAsync(Req(HttpMethod.Get, "/Settings", admin));
            Assert.True(Calendly(await get.Content.ReadAsStringAsync()));  // reflected NOW (cache invalidated, no restart)

            // restore + prove the invalidate works both ways
            await _app.Client.SendAsync(Req(HttpMethod.Put, "/Settings", admin, "{\"calendlyEnabled\":false}"));
            var back = await _app.Client.SendAsync(Req(HttpMethod.Get, "/Settings", admin));
            Assert.False(Calendly(await back.Content.ReadAsStringAsync()));
        }

        [Fact]
        public async Task Only_one_settings_row_ever_exists()
        {
            var admin = _app.MintAdminToken();
            await _app.Client.SendAsync(Req(HttpMethod.Put, "/Settings", admin, "{\"calendlyEnabled\":true}"));
            await _app.Client.SendAsync(Req(HttpMethod.Put, "/Settings", admin, "{\"calendlyEnabled\":false}"));

            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.MyHubSettings.CountAsync()); // upsert at the fixed id -> exactly one row
        }

        [Fact]
        public async Task Put_is_admin_gated()
        {
            var res = await _app.Client.SendAsync(
                Req(HttpMethod.Put, "/Settings", _app.MintToken("subscriber"), "{\"calendlyEnabled\":true}"));
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode); // authenticated but not admin -> 403
        }
    }
}
