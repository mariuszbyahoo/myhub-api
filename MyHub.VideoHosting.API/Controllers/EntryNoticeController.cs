using MyHub.VideoHosting.API.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// KAN-136 (B12a): the entry-notice overlay as an HTML fragment, for the nginx SSI include at the top
    /// of the SPA's index.html (wired in KAN-118 / B9). The markup itself is <see cref="EntryNoticeRenderer"/>'s
    /// — the SSR marketing layout calls the same renderer, so there is one implementation.
    /// </summary>
    [ApiController]
    [Route("entry-notice")]
    [AllowAnonymous]
    public class EntryNoticeController : ControllerBase
    {
        private readonly IEntryNoticeRenderer _renderer;

        public EntryNoticeController(IEntryNoticeRenderer renderer)
        {
            _renderer = renderer;
        }

        /// <summary>
        /// GET /entry-notice/fragment[?lang=xx] — always 200 text/html. The body is the overlay, or EMPTY
        /// when the notice is off or the visitor's <c>entry_notice_ack</c> cookie matches the current
        /// version (an SSI include of an empty body leaves the page untouched).
        /// </summary>
        [HttpGet("fragment")]
        public IActionResult Fragment()
        {
            // The body depends on the visitor's cookie: never stored by the browser, never shared-cached.
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers.Vary = "Cookie";

            return Content(_renderer.Render(Request), "text/html; charset=utf-8");
        }
    }
}
