using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.DeoVR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>
    /// DeoVR integration reconciled to the R2/Worker/HMAC delivery. Stateless HMAC launch tokens
    /// (DeoVR:LaunchTokenSecret) and a descriptor whose <c>path</c> is the R2/Worker-signed HLS master
    /// playlist — the SAME signed delivery 2D playback uses (no Bunny, no Azure). VR metadata fallbacks
    /// (Is3d→true, StereoMode→"tb", ScreenType→"sphere") each log a warning so operators can spot films
    /// whose descriptor fields were never set.
    ///
    /// Config keys:
    ///   DeoVR:LaunchTokenSecret        — 32+ byte secret for HMAC launch-token signing (required)
    ///   DeoVR:LaunchTokenExpirySeconds — token lifetime (default 7200 = 2h)
    ///   Storage:R2:PublicBaseUrl       — Worker host, used to build the public (token-less) thumbnail URL
    /// </summary>
    public class DeoVRService : IDeoVRService
    {
        private readonly IFilmsRepository _films;
        private readonly IPlaybackUrlProviderResolver _playback;
        private readonly ILogger<DeoVRService> _logger;
        private readonly string _publicBaseUrl;
        private readonly string _launchTokenSecret;
        private readonly int _launchTokenExpirySeconds;

        public DeoVRService(
            IFilmsRepository films,
            IPlaybackUrlProviderResolver playback,
            IConfiguration configuration,
            ILogger<DeoVRService> logger)
        {
            _films = films;
            _playback = playback;
            _logger = logger;
            _publicBaseUrl = configuration.GetValue<string>("Storage:R2:PublicBaseUrl")?.TrimEnd('/') ?? string.Empty;
            // Dedicated secret if configured, else reuse the R2 playback signing secret (already set in
            // every environment) so the feature needs no new production secret — the objective sanctions
            // "PlaybackSigningSecret or a dedicated DeoVR:LaunchTokenSecret".
            _launchTokenSecret = configuration.GetValue<string>("DeoVR:LaunchTokenSecret")
                ?? configuration.GetValue<string>("Storage:R2:PlaybackSigningSecret")
                ?? throw new InvalidOperationException("DeoVR:LaunchTokenSecret or Storage:R2:PlaybackSigningSecret is required");
            _launchTokenExpirySeconds = configuration.GetValue<int?>("DeoVR:LaunchTokenExpirySeconds") ?? 7200;
        }

        public (string token, DateTimeOffset expiresAt) GenerateLaunchToken(Guid filmId)
        {
            var expiresAt = DateTimeOffset.UtcNow.AddSeconds(_launchTokenExpirySeconds);
            var token = ComputeLaunchToken(filmId, expiresAt.ToUnixTimeSeconds());
            return (token, expiresAt);
        }

        public bool ValidateLaunchToken(Guid filmId, string token, long expiresUnix)
        {
            if (string.IsNullOrEmpty(token)) return false;
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expiresUnix)
            {
                _logger.LogWarning("Expired DeoVR launch token for film {FilmId}", filmId);
                return false;
            }
            var expected = ComputeLaunchToken(filmId, expiresUnix);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token));
        }

        public async Task<DeoVRDescriptorDto?> BuildDescriptorAsync(Guid filmId)
        {
            var metadata = await _films.GetVideoMetadata(filmId);
            if (metadata == null)
            {
                _logger.LogWarning("[DeoVR] film {FilmId} not found", filmId);
                return null;
            }

            // Resolve the HLS master R2 key from the EXPLICIT job id (videos/{JobId}/master.m3u8) via the
            // one canonical mapping — same as /Playback (#3) — rather than trusting the job id embedded in
            // BlobUrl. Falls back to BlobUrl only for legacy rows (JobId null). Signed with the SAME
            // R2/Worker HMAC 2D playback uses (the VR ladder lives in the namespace the Worker serves).
            var masterKey = VideoStorageKeys.MasterPlaylistKey(metadata.JobId, metadata.BlobUrl?.Trim());
            if (string.IsNullOrEmpty(masterKey))
            {
                _logger.LogWarning("[DeoVR] film {FilmId}: no HLS master key — cannot build descriptor", filmId);
                return null;
            }
            var signed = _playback.Resolve(VideoFormat.TwoD).CreatePlaybackUrl(masterKey);

            var is3d = Resolve(filmId, "Is3d", metadata.Is3d);
            var stereoMode = Resolve(filmId, "StereoMode", metadata.StereoMode, "tb");
            var screenType = Resolve(filmId, "ScreenType", metadata.ScreenType, "sphere");
            var videoLength = ParseVideoLengthSeconds(metadata.Length);

            string? thumbnailUrl = string.IsNullOrEmpty(metadata.ThumbnailName)
                ? null
                : $"{_publicBaseUrl}/thumbnails/{Uri.EscapeDataString(metadata.ThumbnailName)}";

            var descriptor = new DeoVRDescriptorDto
            {
                Path = signed.Url,
                Title = metadata.Name,
                Id = Math.Abs(BitConverter.ToInt32(filmId.ToByteArray(), 0)),
                VideoLength = videoLength,
                Is3d = is3d,
                ScreenType = screenType,
                StereoMode = stereoMode,
                ThumbnailUrl = thumbnailUrl,
                // Single encoding entry pointing at the signed HLS master — the adaptive ladder itself
                // selects the quality (resolution 0 = adaptive), so one HLS source covers every rung.
                Encodings = new List<DeoVREncoding>
                {
                    new() { Name = "hls", VideoSources = new List<DeoVRVideoSource> { new() { Resolution = 0, Url = signed.Url } } }
                }
            };

            _logger.LogInformation(
                "[DeoVR] descriptor resolved: film={FilmId} title=\"{Title}\" is3d={Is3d} stereoMode={StereoMode} " +
                "screenType={ScreenType} videoLength={VideoLength}s hasThumbnail={HasThumbnail}",
                filmId, metadata.Name, is3d, stereoMode, screenType, videoLength, thumbnailUrl != null);

            return descriptor;
        }

        private string ComputeLaunchToken(Guid filmId, long expiresUnix)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_launchTokenSecret));
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{filmId}:{expiresUnix}"));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private bool Resolve(Guid filmId, string field, bool? value)
        {
            if (value.HasValue) return value.Value;
            _logger.LogWarning("[DeoVR] film {FilmId}: {Field} not set — falling back to true (stereoscopic).", filmId, field);
            return true;
        }

        private string Resolve(Guid filmId, string field, string? value, string fallback)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value;
            _logger.LogWarning("[DeoVR] film {FilmId}: {Field} not set — falling back to \"{Fallback}\".", filmId, field, fallback);
            return fallback;
        }

        private static int ParseVideoLengthSeconds(string? length)
        {
            if (string.IsNullOrWhiteSpace(length)) return 0;
            // Whole seconds first: TimeSpan.TryParse reads a bare number as days ("90" = 90 days).
            if (int.TryParse(length, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)) return seconds;
            // Two parts are minutes and seconds, as in VideoProcessingJob.ParseLengthToSeconds: TimeSpan reads "2:05" as 2 h 05 min.
            var parts = length.Split(':');
            if (parts.Length == 2)
                return int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                    && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var secs)
                    ? minutes * 60 + secs : 0;
            if (TimeSpan.TryParse(length, out var ts)) return (int)ts.TotalSeconds;
            return 0;
        }
    }
}
