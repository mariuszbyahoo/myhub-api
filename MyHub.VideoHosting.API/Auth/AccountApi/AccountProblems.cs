using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// RR-API-11 (design §2.2): RFC 9457 ProblemDetails for the <c>/account</c> API, shaped
    /// <c>{type, title, status, traceId, code, errors?}</c>. Built through the framework's
    /// <see cref="ProblemDetailsFactory"/> (registered by <c>AddProblemDetails()</c>) so <c>type</c> and
    /// <c>traceId</c> are filled exactly as for every other framework problem; <see cref="Customize"/> then
    /// guarantees a <c>code</c> on every <c>/account</c> problem, including the ones MVC produces itself
    /// (415 from <c>[Consumes]</c>, 400 model validation, 404, ...).
    /// </summary>
    public static class AccountProblems
    {
        public const string ContentType = "application/problem+json";
        public const string CodeKey = "code";
        public const string ErrorsKey = "errors";
        public const string PathPrefix = "/account";

        public static bool IsAccountPath(HttpRequest request) => request.Path.StartsWithSegments(PathPrefix);

        /// <summary>
        /// <c>ProblemDetailsOptions.CustomizeProblemDetails</c> hook: on <c>/account</c> requests a problem that has
        /// no <c>code</c> yet gets the generic one for its status. Problems elsewhere in the API are untouched.
        /// </summary>
        public static void Customize(ProblemDetailsContext context)
        {
            if (!IsAccountPath(context.HttpContext.Request)) return;
            var problem = context.ProblemDetails;
            if (problem.Extensions.ContainsKey(CodeKey)) return;
            var hasErrors = problem is HttpValidationProblemDetails { Errors.Count: > 0 } || problem.Extensions.ContainsKey(ErrorsKey);
            problem.Extensions[CodeKey] = DefaultCodeFor(problem.Status ?? context.HttpContext.Response.StatusCode, hasErrors);
        }

        /// <summary>The generic code for a framework-produced problem (see <see cref="AccountErrorCodes"/>).</summary>
        public static string DefaultCodeFor(int status, bool hasValidationErrors) => status switch
        {
            StatusCodes.Status400BadRequest => hasValidationErrors ? AccountErrorCodes.ValidationFailed : AccountErrorCodes.BadRequest,
            StatusCodes.Status401Unauthorized => AccountErrorCodes.Unauthorized,
            StatusCodes.Status403Forbidden => AccountErrorCodes.Forbidden,
            StatusCodes.Status404NotFound => AccountErrorCodes.NotFound,
            StatusCodes.Status405MethodNotAllowed => AccountErrorCodes.MethodNotAllowed,
            StatusCodes.Status415UnsupportedMediaType => AccountErrorCodes.UnsupportedMediaType,
            StatusCodes.Status429TooManyRequests => AccountErrorCodes.RateLimited,
            >= 500 => AccountErrorCodes.ServerError,
            _ => AccountErrorCodes.BadRequest,
        };

        /// <summary>Builds the ProblemDetails body (also usable outside MVC, e.g. from middleware).</summary>
        public static ProblemDetails Create(HttpContext httpContext, int status, string code, string? title = null,
            IDictionary<string, string[]>? errors = null)
        {
            var factory = httpContext.RequestServices.GetRequiredService<ProblemDetailsFactory>();
            var problem = factory.CreateProblemDetails(httpContext, statusCode: status, title: title);
            problem.Extensions[CodeKey] = code;
            if (errors != null && errors.Count > 0) problem.Extensions[ErrorsKey] = errors;
            return problem;
        }

        /// <summary>An MVC result writing <see cref="Create"/> as <c>application/problem+json</c>.</summary>
        public static ObjectResult Result(HttpContext httpContext, int status, string code, string? title = null,
            IDictionary<string, string[]>? errors = null)
        {
            var result = new ObjectResult(Create(httpContext, status, code, title, errors)) { StatusCode = status };
            result.ContentTypes.Add(ContentType);
            return result;
        }

        /// <summary>
        /// 400 <c>validation_failed</c> with the Identity password-policy codes (<c>PasswordTooShort</c>,
        /// <c>PasswordRequiresDigit</c>, ...) passed through unchanged in <c>errors.password</c> (design §2.2).
        /// </summary>
        public static ObjectResult PasswordPolicyFailed(HttpContext httpContext, IEnumerable<IdentityError> identityErrors)
            => Result(httpContext, StatusCodes.Status400BadRequest, AccountErrorCodes.ValidationFailed,
                "One or more validation errors occurred.", PasswordErrors(identityErrors));

        /// <summary><c>{ "password": [IdentityError.Code, ...] }</c>, de-duplicated, order kept.</summary>
        public static IDictionary<string, string[]> PasswordErrors(IEnumerable<IdentityError> identityErrors)
            => new Dictionary<string, string[]>
            {
                [AccountErrorCodes.PasswordField] = identityErrors.Select(e => e.Code).Where(c => !string.IsNullOrEmpty(c)).Distinct().ToArray()
            };
    }
}
