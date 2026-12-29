namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>Body of POST /admin/pages — create a new, unpublished page.</summary>
    public class CreatePageRequest
    {
        public string Slug { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }
}
