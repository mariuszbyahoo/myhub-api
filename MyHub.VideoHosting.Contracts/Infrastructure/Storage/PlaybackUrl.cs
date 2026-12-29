using System;

namespace MyHub.VideoHosting.Contracts.Infrastructure.Storage
{
    /// <summary>A time-limited, access-protected playback URL for an HLS master playlist.</summary>
    public class PlaybackUrl
    {
        public PlaybackUrl(string url, DateTimeOffset expiresAt)
        {
            Url = url;
            ExpiresAt = expiresAt;
        }

        public string Url { get; }
        public DateTimeOffset ExpiresAt { get; }
    }
}
