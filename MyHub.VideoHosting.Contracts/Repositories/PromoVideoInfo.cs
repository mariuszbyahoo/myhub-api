using System;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>A promo film in carousel order, carrying just what the /About/promos endpoint needs to
    /// build the player: the metadata id, the poster name, and the fields to sign a playback URL.</summary>
    public class PromoVideoInfo
    {
        public Guid MetadataId { get; set; }
        public string? ThumbnailName { get; set; }
        public string? HlsMasterPlaylistPath { get; set; }
        public VideoFormat VideoFormat { get; set; }
        // The EXPLICIT processing-job id (videos/{JobId}/master.m3u8). Lets the endpoint sign the R2
        // master key from the canonical mapping (VideoStorageKeys) instead of trusting the stored path.
        public Guid? JobId { get; set; }
    }
}
