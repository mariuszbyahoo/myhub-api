using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Utils;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyHub.VideoHosting.API.Composition;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Stored client error logs (the <c>ClientErrors</c> table).
    ///
    /// <para>KAN-150: Admin-only, both actions. This is NOT the exception-handler target: the production
    /// handler is <c>UseMyHubExceptionHandling</c> (Composition/ExceptionHandlingExtensions.cs) and never routes
    /// here, so locking this controller cannot change what a 500 looks like. Anonymously, GET handed every
    /// stored log (which can carry request data) to anyone, and POST was an unbounded, unauthenticated
    /// write into the database. No client (SPA or Razor) calls either action, so there is no public caller
    /// to keep an anonymous or rate-limited path for.</para>
    /// <para>KAN-182: POST still carries the ErrorLog rate-limit policy (per client IP), as defense in depth.</para>
    /// </summary>
    [Route("[controller]")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
    [RequireSpaOrigin]
    public class ErrorController : ControllerBase
    {
        private readonly IErrorLogsService _srv;

        public ErrorController(IErrorLogsService srv)
        {
            _srv = srv;
        }

        [HttpGet]
        public async Task<IActionResult> Index()
        {
            var res = await _srv.GetErrorLogs();
            return Ok(res);
        }

        [HttpPost]
        [EnableRateLimiting(RateLimitingExtensions.ErrorLog)]
        [Consumes("application/json")]
        public async Task<IActionResult> LogNewError([FromBody] ErrorLogDto errorLogRequest)
        {
            // Check if the errorLog property is null or empty
            if (string.IsNullOrEmpty(errorLogRequest.Log))
            {
                return BadRequest("ErrorLog cannot be null or empty.");
            }

            var newError = await _srv.AddNewLog(errorLogRequest.Log);

            if (newError != null)
            {
                return new CreatedObjectResult(newError);
            }
            else
            {
                throw new InvalidOperationException("IErrorLogsRepository returned null with valid input");
            }
        }
    }
}
