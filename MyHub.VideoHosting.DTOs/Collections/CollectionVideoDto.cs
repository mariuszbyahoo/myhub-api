using System;

namespace MyHub.VideoHosting.DTOs.Collections
{
    /// <summary>A video as it appears in a collection listing (admin management + the customer course
    /// page). ThumbnailName comes from the DB; ThumbnailUrl is enriched by the controller the same way
    /// the films listing does (media Worker poster URL), so the client never builds media URLs itself.</summary>
    public class CollectionVideoDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string ThumbnailName { get; set; }
        public string? ThumbnailUrl { get; set; }
    }
}
