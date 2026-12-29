using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Localization;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Admin read/write of the per-instance MyHubSettings singleton, through ISettingsService (the sole
    /// owner). Admin-gated by the canonical role contract (#2) — the one "Admin" policy. No ClientApp UI
    /// this pass.
    /// </summary>
    [Route("[controller]")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
    [RequireSpaOrigin]
    public class SettingsController : ControllerBase
    {
        private readonly ISettingsService _settings;
        // Source of this instance's own asset host: branding assets must be served from it (or be relative).
        private readonly R2Options _r2;
        // Source of the per-deploy payments switch (PaymentMode, via the active provider) — configuration,
        // not stored settings, so it is read here rather than from ISettingsService.
        private readonly ICheckoutService _checkout;

        public SettingsController(ISettingsService settings, R2Options r2, ICheckoutService checkout)
        {
            _settings = settings;
            _r2 = r2;
            _checkout = checkout;
        }

        /// <summary>GET /Settings — the current settings model.</summary>
        [HttpGet]
        public IActionResult Get() => Ok(_settings.Get());

        /// <summary>
        /// GET /Settings/public — the ANONYMOUS public config the SPA needs before login (the cooling-off
        /// mode + window, the payments switch, the web-analytics slice, the branding slice and the entry notice). Explicitly [AllowAnonymous] against the controller-level Admin
        /// policy, and a hand-picked projection (PublicConfigModel) rather than the full settings model,
        /// so no admin-only setting can ever leak through this route by simply being added later.
        /// </summary>
        [HttpGet("public")]
        [AllowAnonymous]
        public ActionResult<PublicConfigModel> GetPublicConfig()
        {
            var settings = _settings.Get();
            return Ok(new PublicConfigModel
            {
                CoolingOffMode = settings.CoolingOffMode.ToString(),
                // Normalised, not raw: the SPA should render the same window the server will enforce.
                CoolingOffDays = CoolingOffPolicy.NormalizeDays(settings.CoolingOffDays),
                // Offer-time only — what a buyer purchasing NOW is promised. A withdraw button on an item
                // somebody ALREADY owns must key off that entitlement's own CanWithdraw (KAN-41).
                WithdrawalAllowed = CoolingOffPolicy.AllowsWithdrawal(settings.CoolingOffMode),
                WaiverVersion = CoolingOffPolicy.CurrentWaiverVersion,
                // On/off only — never the PaymentMode name: which billing arrangement an instance runs on is
                // nobody's business on an anonymous endpoint, and the SPA only needs to hide dead subscribe CTAs.
                PaymentsEnabled = _checkout.PaymentsEnabled,
                WebAnalytics = new WebAnalyticsPublicModel
                {
                    // A NAME, not an ordinal — same contract as CoolingOffMode above.
                    Mode = settings.WebAnalyticsMode.ToString(),
                    Host = settings.WebAnalyticsHost,
                    WebsiteId = settings.WebAnalyticsWebsiteId,
                    RequiresConsent = settings.WebAnalyticsRequiresConsent,
                    // Server-side, so the SPA gates on one boolean instead of re-deriving the rule.
                    Enabled = WebAnalyticsPolicy.IsEnabled(settings)
                },
                // Branding is public by nature — it is visible in the rendered page. Only the branding slice
                // rides along, and re-checked: a hand-edited blob cannot push a url( token or a foreign asset
                // to anonymous visitors (BrandingPolicy.ForPublic). Its enums carry type-level name converters.
                Branding = BrandingPolicy.ForPublic(settings.Branding, _r2.PublicBaseUrl),
                // Shown BEFORE anyone has a session, so it has to be here. Re-checked like branding: a
                // hand-edited blob cannot hand markup or a javascript: redirect to visitors.
                EntryNotice = EntryNoticePolicy.ForPublic(settings.EntryNotice)
            });
        }

        /// <summary>PUT /Settings — replace the settings; returns the persisted model (cache invalidated).</summary>
        [HttpPut]
        public async Task<IActionResult> Update([FromBody] MyHubSettingsModel model)
        {
            if (model == null) return BadRequest("A settings body is required.");
            // Validate BEFORE the write: a rejected settings body must leave the stored singleton
            // untouched, not persist a half-valid analytics config the next Get would serve.
            var invalid = WebAnalyticsPolicy.Validate(model)
                          ?? LanguagePolicy.Validate(model)
                          ?? BrandingPolicy.Validate(model, _r2.PublicBaseUrl)
                          ?? EntryNoticePolicy.Validate(model);
            if (invalid != null) return BadRequest(new { code = invalid });
            await _settings.Update(model);
            return Ok(_settings.Get());
        }
    }
}
