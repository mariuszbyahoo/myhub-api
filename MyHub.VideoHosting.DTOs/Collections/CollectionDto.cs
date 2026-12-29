using MyHub.VideoHosting.DTOs.Films;
using System;

namespace MyHub.VideoHosting.DTOs.Collections
{
    /// <summary>A collection (course): a named grouping of videos sold as a unit. The one-time price
    /// (if any) is the SAME shape as a video's — a collection is a purchasable target exactly like a
    /// video (ContentTargetType.Collection). HasOneTimePrice/OneTimePrice ride along so admin and buy
    /// surfaces render the price without a per-row /ContentPrices/for call.</summary>
    public class CollectionDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        /// <summary>How many videos belong to this collection.</summary>
        public int VideoCount { get; set; }
        /// <summary>Whether an active one-time ContentPrice exists for this collection (existence only).</summary>
        public bool HasOneTimePrice { get; set; }
        /// <summary>The active one-time price (amount+currency) for display, or null.</summary>
        public OneTimePriceInfo? OneTimePrice { get; set; }
    }
}
