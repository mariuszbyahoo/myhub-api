namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>
    /// One auto-generated left-nav entry — a published, in-app (InAppCsr), nav-visible (ShowInNav) page.
    /// Returned by GET /pages/nav, ordered by NavOrder then Title. NavCategory is carried for the later
    /// category-dropdown phase; the flat nav ignores it for now.
    /// </summary>
    public class PageNavItem
    {
        public string Slug { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? NavCategory { get; set; }
        public int NavOrder { get; set; }
    }
}
