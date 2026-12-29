using System;

namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>A row in the admin page list — enough to show and pick a page, without loading its
    /// documents. <see cref="IsPublished"/> is PublishedDoc != null (a page is unpublished until its first
    /// Publish).</summary>
    public class PageSummary
    {
        public string Slug { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public bool IsHome { get; set; }
        public bool IsPublished { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? PublishedAt { get; set; }
    }
}
