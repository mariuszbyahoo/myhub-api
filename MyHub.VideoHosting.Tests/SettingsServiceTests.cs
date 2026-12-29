using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // SettingsService — the sole owner of the MyHubSettings singleton (typed model ⇄ jsonb). Isolated:
    // a fresh in-memory DB + a fresh cache per test, so the get-or-create / invalidate / singleton
    // behaviour is exercised without the shared process-wide state the integration host carries.
    public class SettingsServiceTests
    {
        private static AppDbContext NewDb() => new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private static IMemoryCache NewCache() => new MemoryCache(new MemoryCacheOptions());

        [Fact]
        public void Default_model_has_calendly_disabled()
        {
            Assert.False(new MyHubSettingsModel().CalendlyEnabled);
        }

        [Fact]
        public void Get_returns_defaults_when_no_row()
        {
            var svc = new SettingsService(NewDb(), NewCache());
            Assert.False(svc.Get().CalendlyEnabled); // get-or-create -> defaults, no row required
        }

        [Fact]
        public async Task Update_persists_and_get_reflects_immediately()
        {
            var db = NewDb();
            var svc = new SettingsService(db, NewCache());
            Assert.False(svc.Get().CalendlyEnabled);                          // caches the default
            await svc.Update(new MyHubSettingsModel { CalendlyEnabled = true });
            Assert.True(svc.Get().CalendlyEnabled);                           // cache invalidated -> reflects now
            Assert.Equal(1, await db.MyHubSettings.CountAsync());             // singleton: one row
        }

        [Fact]
        public async Task Update_twice_keeps_a_single_row()
        {
            var db = NewDb();
            var svc = new SettingsService(db, NewCache());
            await svc.Update(new MyHubSettingsModel { CalendlyEnabled = true });
            await svc.Update(new MyHubSettingsModel { CalendlyEnabled = false });
            Assert.Equal(1, await db.MyHubSettings.CountAsync());             // upsert -> still one row
            Assert.False(svc.Get().CalendlyEnabled);
        }
    }
}
