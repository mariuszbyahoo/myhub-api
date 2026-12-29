using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Infrastructure.Storage
{
    /// <summary>
    /// Cheap reachability probe for the object store, consumed by the /health checks. Kept off
    /// <see cref="IVideoStorageProvider"/> so the VR stub (and any future provider) does not have to
    /// pretend to be probeable.
    /// </summary>
    public interface IStorageHealthProbe
    {
        /// <summary>
        /// One metadata round-trip that proves the endpoint answers, the credentials are accepted and
        /// the bucket exists. Throws on any failure; the caller maps that to Unhealthy.
        /// </summary>
        Task ProbeAsync(CancellationToken ct);
    }
}
