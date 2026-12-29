using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// A user comment on a video. Forward-ported from dev's Comments feature. Attaches to
    /// <see cref="VideoMetadata"/> (the VideosMetadata table) and the ASP.NET Identity user
    /// (AspNetUsers) via FK ids — no navigation properties, matching the dev shape. <see cref="IsDeleted"/>
    /// is kept for parity with dev's schema; the controller currently hard-deletes.
    /// </summary>
    public class Comment
    {
        public Guid Id { get; set; }
        public string UserId { get; set; } = string.Empty;
        public Guid VideoMetadataId { get; set; }
        public string Content { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public bool IsDeleted { get; set; }
    }
}
