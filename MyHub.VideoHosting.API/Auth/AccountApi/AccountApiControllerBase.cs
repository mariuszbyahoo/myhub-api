using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// RR-API-11: the <c>/account</c> route group. Every controller of the account JSON API (RR-API-13..17)
    /// derives from this and declares a route under <c>account/...</c>; deriving is what puts it in the group:
    /// <list type="bullet">
    /// <item><see cref="RequireSpaOriginAttribute"/> on every non-GET (Origin + <c>X-CSRF: 1</c>, else 403 <c>csrf_failed</c>);</item>
    /// <item><c>[Consumes("application/json")]</c>: a body of any other type → 415 <c>unsupported_media_type</c>
    /// (HTML forms cannot send JSON, closing form-POST CSRF incl. login CSRF);</item>
    /// <item><c>Cache-Control: no-store</c> on every <c>/account</c> response, and body-less errors become ProblemDetails (<c>UseAccountApiResponses</c>);</item>
    /// <item>errors are ProblemDetails with a <c>code</c> (<see cref="AccountProblems"/>, <see cref="AccountErrorCodes"/>).</item>
    /// </list>
    /// </summary>
    [ApiController]
    [RequireSpaOrigin]
    [Consumes("application/json")]
    public abstract class AccountApiControllerBase : ControllerBase
    {
        /// <summary>A ProblemDetails result with a stable <paramref name="code"/> (see <see cref="AccountErrorCodes"/>).</summary>
        protected ObjectResult AccountProblem(int status, string code, string? title = null, IDictionary<string, string[]>? errors = null)
            => AccountProblems.Result(HttpContext, status, code, title, errors);

        /// <summary>
        /// KAN-233: the 429 <c>rate_limited</c> answer (with <c>Retry-After</c> when known) for a per-account-key limit
        /// taken in the handler through <see cref="Composition.AccountKeyRateLimiter"/>. Same body as the middleware
        /// policies (<see cref="Composition.RateLimitingExtensions.WriteTooManyRequestsAsync"/>).
        /// </summary>
        protected IActionResult RateLimited(int? retryAfterSeconds) => new RateLimitedResult(retryAfterSeconds);

        private sealed class RateLimitedResult : IActionResult
        {
            private readonly int? _retryAfterSeconds;
            public RateLimitedResult(int? retryAfterSeconds) => _retryAfterSeconds = retryAfterSeconds;

            public Task ExecuteResultAsync(ActionContext context) =>
                Composition.RateLimitingExtensions.WriteTooManyRequestsAsync(
                    context.HttpContext, _retryAfterSeconds, context.HttpContext.RequestAborted).AsTask();
        }
    }
}
