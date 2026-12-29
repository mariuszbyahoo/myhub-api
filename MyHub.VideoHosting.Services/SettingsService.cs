using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace MyHub.VideoHosting.Services
{
    /// <summary>
    /// The one owner of the per-instance MyHubSettings singleton. Reads the typed model out of the single
    /// jsonb Data column (shared System.Text.Json options), caches it PROCESS-WIDE (IMemoryCache is a
    /// singleton), and invalidates that cache on every Update — so a settings change is live immediately
    /// with no restart/redeploy (ad2). The row is upserted at the fixed SingletonId; a DB CHECK constraint
    /// makes a second row impossible. Get returns defaults when no row exists yet (get-or-create).
    /// </summary>
    public class SettingsService : ISettingsService
    {
        private readonly AppDbContext _db;
        private readonly IMemoryCache _cache;
        // Stable process-wide key: there is exactly one settings singleton per instance. Public so a test
        // can reset the shared cache to exercise the no-row get-or-create path.
        public const string CacheKey = "myhub-settings";

        public SettingsService(AppDbContext db, IMemoryCache cache)
        {
            _db = db;
            _cache = cache;
        }

        public MyHubSettingsModel Get() =>
            _cache.GetOrCreate(CacheKey, _ =>
            {
                var row = _db.MyHubSettings.AsNoTracking()
                    .FirstOrDefault(s => s.Id == MyHubSettings.SingletonId);
                if (row == null || string.IsNullOrWhiteSpace(row.Data))
                    return new MyHubSettingsModel(); // get-or-create: defaults when no row yet
                return JsonSerializer.Deserialize<MyHubSettingsModel>(row.Data, SettingsJson.Options)
                       ?? new MyHubSettingsModel();
            })!;

        public async Task Update(MyHubSettingsModel model)
        {
            var json = JsonSerializer.Serialize(model ?? new MyHubSettingsModel(), SettingsJson.Options);
            var row = await _db.MyHubSettings.FirstOrDefaultAsync(s => s.Id == MyHubSettings.SingletonId);
            if (row == null)
            {
                row = new MyHubSettings { Id = MyHubSettings.SingletonId, Data = json };
                _db.MyHubSettings.Add(row); // upsert -> only ever the singleton row (also DB-guarded)
            }
            else
            {
                row.Data = json;
            }
            await _db.SaveChangesAsync();
            _cache.Remove(CacheKey); // invalidate — the next Get reloads from the DB (runtime, no restart)
        }
    }
}
