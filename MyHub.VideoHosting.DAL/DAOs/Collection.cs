using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// A named grouping of videos that can be sold as a unit (per-collection one-time purchase).
    /// A video's membership is <see cref="VideoMetadata.CollectionId"/>. NULL CollectionId means the
    /// "default collection", which is NOT a purchasable unit in the MVP (see the access resolver).
    /// </summary>
    public class Collection
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }
}
