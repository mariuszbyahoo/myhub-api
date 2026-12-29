using System.Threading.Tasks;
using MyHub.VideoHosting.DTOs.Settings;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// The SOLE owner of the per-instance MyHubSettings singleton — read + cache + invalidate-on-write.
    /// Everything else asks it; nothing binds the storage directly. Fully RUNTIME: an Update invalidates
    /// the cache so the next Get reflects it immediately, with no restart/redeploy. IPageService mirrors
    /// this shape.
    /// </summary>
    public interface ISettingsService
    {
        /// <summary>The current settings (cached; get-or-create — returns defaults when no row exists yet).</summary>
        MyHubSettingsModel Get();

        /// <summary>Persist the settings (upsert the singleton row) and invalidate the cache.</summary>
        Task Update(MyHubSettingsModel model);
    }
}
