using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>RR-API-11 composition: CORS policies, the <c>/account</c> no-store rule and ProblemDetails.</summary>
    public static class AccountApiExtensions
    {
        public const string ProductionCorsPolicy = "Production";
        public const string DevelopmentCorsPolicy = "Development";

        /// <summary>
        /// Request headers a cross-origin SPA call may send. The SPAs only send <c>Content-Type</c> (verified in both
        /// clients before tightening); <c>X-CSRF</c> is the account API CSRF header; <c>Accept-Language</c> for
        /// localized problems. <c>Accept</c> and friends are CORS-safelisted and need no entry.
        /// </summary>
        public static readonly string[] AllowedHeaders = { "Content-Type", RequireSpaOriginAttribute.HeaderName, "Accept-Language" };

        /// <summary>
        /// Methods the SPAs use cross-origin. PATCH is kept although design §2.3 lists only GET/POST/PUT/DELETE:
        /// both clients send PATCH (FilmEditor -> /Blobs, PagesAdmin -> /admin/pages/{slug}/meta) and would break.
        /// </summary>
        public static readonly string[] AllowedMethods = { "GET", "POST", "PUT", "PATCH", "DELETE" };

        public static readonly TimeSpan PreflightMaxAge = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Registers <paramref name="origins"/> as a singleton and the two CORS policies: Production allows the
        /// <c>ClientUrl</c> origins, Development the CRA dev server; both with credentials and the same header/method
        /// allowlists, so a header the SPA starts sending fails in dev first.
        /// </summary>
        public static IServiceCollection AddMyHubCors(this IServiceCollection services, SpaOrigins origins)
        {
            services.AddSingleton(origins);
            services.AddCors(options =>
            {
                options.AddPolicy(ProductionCorsPolicy, policy => Configure(policy, origins.ClientOrigins.ToArray()));
                options.AddPolicy(DevelopmentCorsPolicy, policy => Configure(policy, SpaOrigins.DevelopmentOrigin));
            });
            return services;
        }

        private static void Configure(CorsPolicyBuilder policy, params string[] origins) => policy
            .WithOrigins(origins)
            .WithHeaders(AllowedHeaders)
            .WithMethods(AllowedMethods)
            .SetPreflightMaxAge(PreflightMaxAge)
            .AllowCredentials();

        /// <summary>
        /// RFC 9457 ProblemDetails for the whole app (<c>AddProblemDetails()</c>), with the <c>/account</c> hook that
        /// guarantees a <c>code</c> (see <see cref="AccountProblems.Customize"/>). Problems elsewhere keep their shape.
        /// </summary>
        public static IServiceCollection AddMyHubProblemDetails(this IServiceCollection services)
            => services.AddProblemDetails(options => options.CustomizeProblemDetails = AccountProblems.Customize);

        /// <summary>
        /// Response rules for everything under <c>/account</c>. Register early (outermost), so they also cover
        /// responses produced by later middleware:
        /// <list type="bullet">
        /// <item><c>Cache-Control: no-store</c> on every response — success, error, 404 and 500 alike;</item>
        /// <item>an error status with no body (the 415 that endpoint selection returns for a <c>[Consumes]</c>
        /// mismatch, a routing 404/405, an auth challenge 401/403) is written as ProblemDetails with a generic
        /// <c>code</c>, so the SPA always gets <c>{type,title,status,traceId,code}</c>. Requests whose
        /// <c>Accept</c> excludes JSON keep the bare status (the problem writer declines them).</item>
        /// </list>
        /// </summary>
        public static IApplicationBuilder UseAccountApiResponses(this IApplicationBuilder app)
            => app.Use(async (ctx, next) =>
            {
                if (!AccountProblems.IsAccountPath(ctx.Request))
                {
                    await next(ctx);
                    return;
                }

                ctx.Response.OnStarting(state =>
                {
                    var response = (HttpResponse)state;
                    response.Headers[HeaderNames.CacheControl] = "no-store";
                    response.Headers.Remove(HeaderNames.Pragma);
                    response.Headers.Remove(HeaderNames.Expires);
                    return Task.CompletedTask;
                }, ctx.Response);

                await next(ctx);

                var status = ctx.Response.StatusCode;
                if (status < 400 || ctx.Response.HasStarted || ctx.Response.ContentLength > 0 || ctx.Response.ContentType != null)
                    return;
                var writer = ctx.RequestServices.GetService<IProblemDetailsService>();
                if (writer == null) return;
                await writer.TryWriteAsync(new ProblemDetailsContext { HttpContext = ctx });
            });
    }
}
