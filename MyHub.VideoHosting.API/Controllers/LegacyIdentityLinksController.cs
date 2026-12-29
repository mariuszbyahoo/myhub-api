using MyHub.VideoHosting.API.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// KAN-251 (RR-API-31, design razor-removal §2.8): emails sent before the Razor account pages were removed link to
    /// <c>/Identity/Account/{ConfirmEmail|ResetPassword|ConfirmEmailChange}</c>. Each of those links is answered with a
    /// 302 to its SPA route. Nothing is validated or consumed here: the SPA posts the code to the <c>/account</c> API.
    /// <para>
    /// Only the parameters the SPA route takes are forwarded, so the <c>returnUrl</c> of old activation links is dropped.
    /// A missing parameter is forwarded empty and the SPA shows its invalid-link state. Route matching is
    /// case-insensitive (old links use both <c>/Identity/</c> and <c>/identity/</c>).
    /// </para>
    /// <para>
    /// TEMPORARY. Removal date: 30 days after the production deploy of KAN-251 on the LAST instance, so never before
    /// 2027-01-13 (merged to dev on 2026-12-14). Delete this class and its tests in KAN-254 (RR-API-32).
    /// </para>
    /// </summary>
    [Route("Identity/Account")]
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)] // the Location header carries a one-time code
    public sealed class LegacyIdentityLinksController : ControllerBase
    {
        private readonly IAccountLinkBuilder _links;

        public LegacyIdentityLinksController(IAccountLinkBuilder links) => _links = links;

        [HttpGet("ConfirmEmail")]
        public IActionResult ConfirmEmail([FromQuery] string? userId, [FromQuery] string? code)
            => Redirect(_links.ConfirmEmail(userId ?? string.Empty, code ?? string.Empty));

        [HttpGet("ResetPassword")]
        public IActionResult ResetPassword([FromQuery] string? code)
            => Redirect(_links.ResetPassword(code ?? string.Empty));

        [HttpGet("ConfirmEmailChange")]
        public IActionResult ConfirmEmailChange([FromQuery] string? userId, [FromQuery] string? email, [FromQuery] string? code)
            => Redirect(_links.ConfirmEmailChange(userId ?? string.Empty, email ?? string.Empty, code ?? string.Empty));
    }
}
