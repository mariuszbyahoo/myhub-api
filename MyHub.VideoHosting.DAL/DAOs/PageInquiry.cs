using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>One inquiry sent through an internal inquiry form. Holds what the visitor typed and nothing else: no IP,
    /// no user agent.</summary>
    public class PageInquiry
    {
        public Guid Id { get; set; }
        public Guid PageId { get; set; }
        /// <summary>The form's anchor id on the page.</summary>
        public string SectionId { get; set; } = string.Empty;
        /// <summary>Field name -> value, as a JSON object.</summary>
        public string Payload { get; set; } = "{}";
        public DateTime CreatedUtc { get; set; }
        /// <summary>Always true: without consent nothing is stored.</summary>
        public bool Consent { get; set; }
    }
}
