namespace MyHub.VideoHosting.API.Marketing
{
    /// <summary>The one place that builds a promo film's public poster URL from the R2 public base +
    /// thumbnail name — the same shape the /About promo carousel uses. Null when either part is missing.</summary>
    public static class ShowcasePoster
    {
        public static string? Url(string? publicBaseUrl, string? thumbnailName)
        {
            if (string.IsNullOrWhiteSpace(publicBaseUrl) || string.IsNullOrWhiteSpace(thumbnailName))
                return null;
            return $"{publicBaseUrl!.TrimEnd('/')}/thumbnails/{thumbnailName}";
        }
    }
}
