namespace MyHub.VideoHosting.API.Composition
{
    /// <summary>
    /// Clickjacking protection: no site may frame an HTML page the API serves (marketing pages, the draft preview, the
    /// Hangfire dashboard). Nothing frames them today. An Embed section is unaffected: it frames another site in our page.
    /// </summary>
    public static class FrameProtectionExtensions
    {
        public const string ContentSecurityPolicy = "frame-ancestors 'none'";

        public static IApplicationBuilder UseFrameProtection(this IApplicationBuilder app) => app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                if (headers.ContentType.ToString().StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    headers.ContentSecurityPolicy = ContentSecurityPolicy;
                    headers.XFrameOptions = "DENY";
                }
                return Task.CompletedTask;
            });
            return next(context);
        });
    }
}
