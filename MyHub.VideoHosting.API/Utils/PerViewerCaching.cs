using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace MyHub.VideoHosting.API.Utils
{
    /// <summary>
    /// KAN-164 cache rule for responses that carry per-viewer fields (owned, likedByMe, inWatchlist, progressSeconds).
    /// <list type="bullet">
    /// <item>Every such response sends <c>Vary: Authorization</c>, so a cache that honours Vary never answers one
    /// caller with a response built for another.</item>
    /// <item>An AUTHENTICATED response also sends <c>Cache-Control: private, no-store</c>: no shared cache (Cloudflare,
    /// a proxy, the ASP.NET OutputCache) may store it. A Cloudflare Cache Rule that ignores Vary still respects
    /// no-store unless it is configured to override the origin's headers.</item>
    /// <item>An ANONYMOUS response is the same for everyone, so its caching headers are left unchanged (it may stay
    /// cacheable).</item>
    /// </list>
    /// None of these endpoints carries [OutputCache] (there is no base policy), so nothing is stored server-side.
    /// </summary>
    public static class PerViewerCaching
    {
        public const string AuthenticatedCacheControl = "private, no-store";

        public static void Apply(HttpResponse response, string? viewerUserId)
        {
            response.Headers.Append(HeaderNames.Vary, HeaderNames.Authorization);
            if (!string.IsNullOrWhiteSpace(viewerUserId))
                response.Headers.CacheControl = AuthenticatedCacheControl;
        }
    }
}
