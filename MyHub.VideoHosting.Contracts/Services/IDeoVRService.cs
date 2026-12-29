using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.DTOs.DeoVR;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// DeoVR integration: stateless HMAC launch tokens and descriptor assembly. The descriptor's
    /// <c>path</c> is the R2/Worker-signed HLS master (same signed delivery as 2D playback).
    /// </summary>
    public interface IDeoVRService
    {
        /// <summary>
        /// Generates a short-lived stateless launch token for a film. HMAC-SHA256 over
        /// "{filmId}:{expiresUnixSeconds}" using DeoVR:LaunchTokenSecret. No DB writes.
        /// </summary>
        (string token, DateTimeOffset expiresAt) GenerateLaunchToken(Guid filmId);

        /// <summary>Validates a launch token; false if expired or the signature does not match.</summary>
        bool ValidateLaunchToken(Guid filmId, string token, long expiresUnix);

        /// <summary>
        /// Builds the DeoVR descriptor: <c>path</c> = the R2/Worker-signed HLS master playlist URL,
        /// plus stereo/screen/is3d resolved from VideoMetadata (with logged fallbacks). Returns null
        /// when the film is missing or has no playable master.
        /// </summary>
        Task<DeoVRDescriptorDto?> BuildDescriptorAsync(Guid filmId);
    }
}
