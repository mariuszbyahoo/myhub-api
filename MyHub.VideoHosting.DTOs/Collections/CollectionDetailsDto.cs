using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Collections
{
    /// <summary>A single collection with its member videos — powers both the admin management view
    /// (assign/unassign) and the public course page (name + videos + "buy the whole course").</summary>
    public class CollectionDetailsDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public bool HasOneTimePrice { get; set; }
        public OneTimePriceInfo? OneTimePrice { get; set; }
        public List<CollectionVideoDto> Videos { get; set; } = new List<CollectionVideoDto>();
    }
}
