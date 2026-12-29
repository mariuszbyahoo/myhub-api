namespace MyHub.VideoHosting.Contracts.Infrastructure.Storage
{
    /// <summary>
    /// Provider-agnostic issuer of protected playback URLs for a video's HLS master playlist.
    /// The caller MUST have authorized the viewer (subscription check) before calling.
    ///
    /// The concrete provider is purely an implementation detail of the storage/CDN choice:
    ///  - the R2 implementation issues a URL fronted by the media-delivery Cloudflare Worker
    ///    (short-lived HMAC token),
    ///  - a future Bunny (or other) implementation would issue that provider's signed URL.
    /// Callers depend only on this interface, so swapping storage/CDN never touches playback
    /// callers or the frontend.
    /// </summary>
    public interface IPlaybackUrlProvider
    {
        /// <summary>The video format this provider serves (used for routing/selection).</summary>
        VideoFormat Format { get; }

        /// <summary>
        /// Issue a protected, time-limited playback URL for the HLS master playlist at
        /// <paramref name="masterPlaylistStoragePath"/> (bucket-relative, e.g.
        /// "videos/{id}/master.m3u8").
        /// </summary>
        PlaybackUrl CreatePlaybackUrl(string masterPlaylistStoragePath);
    }
}
