using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;

namespace MyHub.VideoHosting.API.Composition
{
    /// <summary>
    /// KAN-149: the global unhandled-exception seam. Development keeps the developer exception page; every
    /// other environment answers with an RFC 7807 ProblemDetails carrying only status 500, a generic title
    /// and the traceId — never the message, stack, exception type or inner exception (the previous handler
    /// serialized the whole Exception, leaking types, paths and config key names). The full exception is
    /// still logged server-side by the ExceptionHandlerMiddleware itself, as before; the traceId in the
    /// response is what correlates a client report with that log entry.
    /// </summary>
    public static class ExceptionHandlingExtensions
    {
        public const string GenericTitle = "An unexpected error occurred.";
        public const string ProblemType = "https://tools.ietf.org/html/rfc9110#section-15.6.1";

        public static IApplicationBuilder UseMyHubExceptionHandling(this IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
                return app;
            }

            app.UseExceptionHandler(errorApp => errorApp.Run(WriteProblemDetailsAsync));
            return app;
        }

        /// <summary>
        /// The id a client can quote back: the W3C trace id of the request activity when there is one (what
        /// the logs carry), else the ASP.NET request id. Same rule ASP.NET uses for its own ProblemDetails.
        /// </summary>
        public static string TraceIdFor(HttpContext context) => Activity.Current?.Id ?? context.TraceIdentifier;

        private static Task WriteProblemDetailsAsync(HttpContext context)
        {
            var problem = new ProblemDetails
            {
                Type = ProblemType,
                Title = GenericTitle,
                Status = StatusCodes.Status500InternalServerError,
            };
            problem.Extensions["traceId"] = TraceIdFor(context);
            // RR-API-11: every /account problem carries a stable `code` for the SPA.
            if (MyHub.VideoHosting.API.Auth.AccountApi.AccountProblems.IsAccountPath(context.Request))
                problem.Extensions[MyHub.VideoHosting.API.Auth.AccountApi.AccountProblems.CodeKey] =
                    MyHub.VideoHosting.API.Auth.AccountApi.AccountErrorCodes.ServerError;

            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
        }
    }
}
