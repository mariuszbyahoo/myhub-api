using System.Globalization;
using MyHub.VideoHosting.API.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.API.Composition
{
    /// <summary>
    /// RR-API-21 (design §2.5): what an empty error response (status ≥ 400, no body) turns into.
    /// Browser navigations (<see cref="WantsHtml"/>) get <c>302 {SpaBaseUrl}/error?status=&lt;int&gt;</c> — only the
    /// integer, never a message or traceId in the URL; the SPA owns the copy. Everything else gets
    /// <c>application/problem+json</c> through <see cref="IProblemDetailsService"/>, so a fetch never receives an
    /// empty, type-less body (which Safari saves as a download). Responses that already carry a body (e.g. the 500
    /// ProblemDetails written by <see cref="ExceptionHandlingExtensions"/>, or a controller's own ProblemDetails)
    /// are left alone.
    /// </summary>
    public static class StatusCodeHandlingExtensions
    {
        public const string SpaErrorPath = "/error";

        /// <summary>Registers <see cref="IProblemDetailsService"/>, which writes the non-browser error bodies.</summary>
        public static IServiceCollection AddMyHubStatusCodeHandling(this IServiceCollection services) =>
            services.AddProblemDetails();

        public static IApplicationBuilder UseMyHubStatusCodeHandling(this IApplicationBuilder app, AuthOptions options)
        {
            var spaBaseUrl = options.SpaBaseUrl.TrimEnd('/');
            return app.UseStatusCodePages(ctx => HandleAsync(ctx.HttpContext, spaBaseUrl));
        }

        /// <summary>
        /// A browser navigation prefers text/html; fetch/XHR/API calls send */* (or JSON). Decides whether an
        /// error or auth failure should become a redirect or a raw status (+ ProblemDetails).
        /// </summary>
        public static bool WantsHtml(HttpRequest request) =>
            request.Headers.TryGetValue("Accept", out var accept)
            && accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);

        // Only reached for an empty-bodied 400–599 response that has not started (StatusCodePagesMiddleware's rule).
        private static async Task HandleAsync(HttpContext context, string spaBaseUrl)
        {
            var status = context.Response.StatusCode;
            if (WantsHtml(context.Request))
            {
                context.Response.Redirect($"{spaBaseUrl}{SpaErrorPath}?status={status.ToString(CultureInfo.InvariantCulture)}");
                return;
            }

            var problemDetails = context.RequestServices.GetService<IProblemDetailsService>();
            if (problemDetails != null
                && await problemDetails.TryWriteAsync(new ProblemDetailsContext
                {
                    HttpContext = context,
                    ProblemDetails = new ProblemDetails { Status = status },
                }))
                return;

            // No writer accepted the request's Accept header (e.g. "image/*"): still never an empty, type-less body.
            var fallback = new ProblemDetails { Status = status, Title = ReasonPhrases.GetReasonPhrase(status) };
            fallback.Extensions["traceId"] = ExceptionHandlingExtensions.TraceIdFor(context);
            await context.Response.WriteAsJsonAsync(fallback, options: null, contentType: "application/problem+json");
        }
    }
}
