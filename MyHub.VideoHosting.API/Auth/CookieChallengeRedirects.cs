using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// The Identity application cookie's challenge/forbid behaviour (RR-API-22, design §2.4 "Cookie challenge").
    /// <list type="bullet">
    /// <item>fetch/XHR (no <c>text/html</c> in <c>Accept</c>): a raw 401/403 the SPA can act on — never an HTML
    /// redirect (which would defeat the SPA's 401-retry).</item>
    /// <item>browser navigation: login → <c>302 {SpaBaseUrl}/login</c> (LoginLanding,
    /// which starts PKCE); access denied → <c>302 {SpaBaseUrl}/error?status=403</c> (the SPA error screen,
    /// design §2.5). No return URL is carried.</item>
    /// </list>
    /// </summary>
    public static class CookieChallengeRedirects
    {
        public static void Apply(CookieAuthenticationOptions options, AuthOptions authOptions, IAccountLinkBuilder links)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (authOptions == null) throw new ArgumentNullException(nameof(authOptions));
            if (links == null) throw new ArgumentNullException(nameof(links));

            var spaAccessDenied = authOptions.SpaBaseUrl.TrimEnd('/') + "/error?status=403";

            options.Events.OnRedirectToLogin = ctx =>
            {
                if (WantsHtml(ctx.Request)) ctx.Response.Redirect(links.LoginLanding());
                else ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = ctx =>
            {
                if (WantsHtml(ctx.Request)) ctx.Response.Redirect(spaAccessDenied);
                else ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        }

        /// <summary>A browser navigation prefers text/html; fetch/XHR/API calls send */* (or JSON).</summary>
        public static bool WantsHtml(HttpRequest request) =>
            request.Headers.TryGetValue("Accept", out var accept)
            && accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }
}
