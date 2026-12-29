using System;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Lightweight, anonymous deploy-verification endpoint: the commit SHA baked into the image
    /// (COMMIT_SHA build-arg, set by CI) + the build time (the assembly's last-write time). Read-only, no
    /// side effects — lets a deploy be verified without minting a token.
    /// </summary>
    [Route("version")]
    [ApiController]
    [AllowAnonymous]
    public class VersionController : ControllerBase
    {
        [HttpGet]
        public IActionResult Get()
        {
            var commit = Environment.GetEnvironmentVariable("COMMIT_SHA");
            if (string.IsNullOrWhiteSpace(commit)) commit = "unknown";

            string? buildTime = null;
            try
            {
                var location = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(location) && System.IO.File.Exists(location))
                    buildTime = System.IO.File.GetLastWriteTimeUtc(location).ToString("o");
            }
            catch { /* best effort — buildTime stays null */ }

            return Ok(new
            {
                commit,
                buildTime,
                version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
            });
        }
    }
}
