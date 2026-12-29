using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Films
{
    /// <summary>Body of POST /Films/featured — the video to append to the shelf.</summary>
    public class FeaturedAddDto
    {
        public Guid VideoId { get; set; }
    }

    /// <summary>Body of PUT /Films/featured/order — the FULL featured set in the desired order.</summary>
    public class FeaturedOrderDto
    {
        public List<Guid> OrderedVideoIds { get; set; }
    }
}
