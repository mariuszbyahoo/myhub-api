using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using System;
using System.Security.Cryptography;
using System.Text;

namespace MyHub.VideoHosting.Infrastructure.Storage
{
    /// <summary>
    /// Issues playback URLs for the 2D path, fronted by the media-delivery Cloudflare Worker.
    ///
    /// SHARED-SECRET CONTRACT with /workers/media-delivery:
    ///   token = base64url( HMAC_SHA256( PlaybackSigningSecret, "{id}:{exp}" ) )
    ///   where {id}  = the path segment after "videos/" (the object prefix the token authorizes),
    ///         {exp} = token expiry as unix seconds.
    ///   URL   = {PublicBaseUrl}/videos/{id}/master.m3u8?token={token}&exp={exp}
    /// The player must append the SAME token+exp query params to every sub-request (variant
    /// playlists + segments) under videos/{id}/. The Worker recomputes the HMAC from the {id}
    /// in the request path and rejects mismatches/expired tokens.
    /// </summary>
    public class R2PlaybackUrlProvider : IPlaybackUrlProvider
    {
        private readonly R2Options _options;

        public VideoFormat Format => VideoFormat.TwoD;

        public R2PlaybackUrlProvider(R2Options options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public PlaybackUrl CreatePlaybackUrl(string masterPlaylistStoragePath)
        {
            if (string.IsNullOrWhiteSpace(_options.PublicBaseUrl))
                throw new InvalidOperationException("Storage:R2:PublicBaseUrl (media-delivery Worker host) is not configured.");
            if (string.IsNullOrWhiteSpace(_options.PlaybackSigningSecret))
                throw new InvalidOperationException("Storage:R2:PlaybackSigningSecret is not configured.");

            var path = masterPlaylistStoragePath.TrimStart('/');
            var id = ExtractVideosId(path);

            var ttl = _options.PlaybackTokenTtlMinutes > 0 ? _options.PlaybackTokenTtlMinutes : 240;
            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(ttl);
            var exp = expiresAt.ToUnixTimeSeconds();
            var token = Sign($"{id}:{exp}", _options.PlaybackSigningSecret);

            var baseUrl = _options.PublicBaseUrl.TrimEnd('/');
            var url = $"{baseUrl}/{path}?token={token}&exp={exp}";
            return new PlaybackUrl(url, expiresAt);
        }

        /// <summary>Returns the object-prefix id from a "videos/{id}/..." path.</summary>
        private static string ExtractVideosId(string path)
        {
            var parts = path.Split('/');
            // ["videos","{id}","master.m3u8"] -> {id}
            if (parts.Length >= 2 && string.Equals(parts[0], "videos", StringComparison.OrdinalIgnoreCase))
                return parts[1];
            return parts.Length >= 2 ? parts[1] : path;
        }

        private static string Sign(string message, string secret)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
            return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }
}
