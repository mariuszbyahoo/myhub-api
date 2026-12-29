namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// Attributes of the token cookies (<c>stac</c>, <c>ltrt</c>), shared by every place that issues or deletes them.
    /// SameSite=Lax in every environment: <see cref="AuthOptions"/> refuses to start unless the API and the SPA are https
    /// hosts under one registrable domain, so each SPA call is same-site. That includes local development, where the two
    /// differ only in port. Never a Domain: the cookies stay host-only.
    /// </summary>
    public static class TokenCookies
    {
        public static CookieOptions Options() => new() { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax };
    }
}
