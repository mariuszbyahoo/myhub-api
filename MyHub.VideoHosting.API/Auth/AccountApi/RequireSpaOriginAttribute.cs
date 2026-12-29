using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// RR-API-11 (design §2.3): CSRF protection for every cookie-authenticated, state-changing endpoint called by the
    /// SPA. <c>CsrfCoverageTests</c> fails for a non-GET action without it. Layers checked here:
    /// <list type="number">
    /// <item><c>Origin</c> present and exactly one of the <see cref="SpaOrigins"/> (<c>ClientUrl</c>). Covers a
    /// same-site attacker (a compromised sibling subdomain), which SameSite cookies do not stop.</item>
    /// <item>Header <c>X-CSRF: 1</c>. A cross-origin page cannot set it without a CORS preflight, which fails for
    /// any origin outside <c>ClientUrl</c>.</item>
    /// </list>
    /// Either failure → 403 ProblemDetails <c>csrf_failed</c>. Under <c>/account</c> a third layer, JSON-only bodies
    /// (415), is <c>[Consumes("application/json")]</c> next to this attribute.
    /// <para>
    /// Deliberately NOT ASP.NET antiforgery tokens: they are bound to the user and change at sign-in, the class
    /// of failure behind <c>LoginDoubleSubmitTests</c> / #118. Safe methods (GET, HEAD, OPTIONS, TRACE) pass —
    /// no action changes state on them. Runs before the other authorization filters, so a
    /// forged request costs no authentication work.
    /// </para>
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
    public sealed class RequireSpaOriginAttribute : Attribute, IAuthorizationFilter, IOrderedFilter
    {
        public const string HeaderName = "X-CSRF";
        public const string HeaderValue = "1";

        public int Order => -1000;

        /// <summary>
        /// Checks the Origin only, not <c>X-CSRF</c>. For <c>/auth/token</c>, whose request shape RFC 6749 fixes: a
        /// browser always sends Origin with a cross-origin POST and a page cannot forge it.
        /// </summary>
        public bool OriginOnly { get; set; }

        public void OnAuthorization(AuthorizationFilterContext context)
        {
            var http = context.HttpContext;
            var request = http.Request;
            if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
                || HttpMethods.IsOptions(request.Method) || HttpMethods.IsTrace(request.Method))
                return;

            var reason = Check(request, http.RequestServices.GetRequiredService<SpaOrigins>(), OriginOnly);
            if (reason == null) return;

            http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger<RequireSpaOriginAttribute>()
                .LogInformation("CSRF check failed for {Method} {Path}: {Reason}", request.Method, request.Path, reason);
            context.Result = AccountProblems.Result(http, StatusCodes.Status403Forbidden, AccountErrorCodes.CsrfFailed,
                "The request did not come from an allowed origin.");
        }

        /// <summary>Null when the request passes; otherwise a short log-safe reason.</summary>
        public static string? Check(HttpRequest request, SpaOrigins origins, bool originOnly = false)
        {
            var originValues = request.Headers.Origin;
            if (originValues.Count == 0 || string.IsNullOrWhiteSpace(originValues[0])) return "missing Origin";
            if (originValues.Count > 1 || !origins.IsAllowed(originValues[0])) return "Origin not allowed";
            if (originOnly) return null;

            var csrf = request.Headers[HeaderName];
            if (csrf.Count != 1 || !string.Equals(csrf[0], HeaderValue, StringComparison.Ordinal)) return $"missing {HeaderName}: {HeaderValue}";

            return null;
        }
    }
}
