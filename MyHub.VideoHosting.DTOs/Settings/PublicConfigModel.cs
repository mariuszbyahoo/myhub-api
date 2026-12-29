namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// The ANONYMOUS-readable slice of the per-instance settings — everything the SPA needs to render
    /// the right purchase copy before anyone logs in, and NOTHING else. Deliberately a hand-picked
    /// projection rather than the whole MyHubSettingsModel, so adding an internal/admin-only setting can
    /// never leak by accident.
    /// </summary>
    public class PublicConfigModel
    {
        /// <summary>The instance's cooling-off mode, as a NAME ("DelayedAccess" | "ImmediateWithWaiver" |
        /// "None") so the SPA contract does not depend on enum ordinals.</summary>
        public string CoolingOffMode { get; set; } = Settings.CoolingOffMode.None.ToString();

        /// <summary>Effective cooling-off window in days (already normalised — never zero or negative).</summary>
        public int CoolingOffDays { get; set; }

        /// <summary>
        /// An OFFER-TIME hint: whether this instance offers a withdrawal window to someone buying NOW
        /// (false only for <see cref="Settings.CoolingOffMode.None"/>). Its legitimate readers are the
        /// PURCHASE flow — which copy to show before the buyer pays — and the admin panel.
        /// <para>
        /// ⚠ NOT a per-purchase permission, and never what a withdraw button on an OWNED item is gated on
        /// (KAN-41). The mode can change after a sale; the right an existing purchase carries is fixed on
        /// its own row, so on an instance switched to None this reads false while buyers still inside
        /// their window genuinely can withdraw and the API would honour it. For owned items use the
        /// per-entitlement <c>CanWithdraw</c> field on GET /Entitlements/mine instead.
        /// </para>
        /// </summary>
        public bool WithdrawalAllowed { get; set; }

        /// <summary>The waiver text revision the backend expects back in checkout metadata when the
        /// buyer waives their withdrawal right.</summary>
        public string? WaiverVersion { get; set; }

        /// <summary>
        /// Whether this deployment takes payments at all (false on PaymentMode=None). Lets the SPA drop
        /// subscribe/buy CTAs that would only ever reach a 503. Deliberately a boolean, NOT the mode name:
        /// "Standalone" vs "Connect" would tell anonymous visitors about the instance's billing arrangement
        /// for no functional gain. Derived from configuration, not stored settings.
        /// </summary>
        public bool PaymentsEnabled { get; set; }

        /// <summary>
        /// The web-analytics slice the SPA needs to decide whether to inject a beacon, and which one.
        /// Anonymous by necessity — the beacon loads for logged-out visitors too, and these values are
        /// public by nature anyway (they end up in the client-side script tag for anyone to read).
        /// </summary>
        public WebAnalyticsPublicModel WebAnalytics { get; set; } = new();

        /// <summary>
        /// The branding slice — identity assets, theme preset, token overrides, layout variants and copy
        /// overrides. Anonymous by necessity (the logged-out landing page is branded too) and public by
        /// nature (all of it is visible in the rendered page). Re-checked on the way out
        /// (BrandingPolicy.ForPublic), so a hand-edited settings blob cannot hand an unsafe value to visitors.
        /// Layout enums serialize as NAMES via their type-level converters.
        /// </summary>
        public BrandingModel Branding { get; set; } = new();

        /// <summary>
        /// The entry-notice slice. Anonymous by definition — the notice is shown to visitors who have no
        /// session yet. Re-checked on the way out (EntryNoticePolicy.ForPublic), and a disabled notice carries
        /// only its switch and version, never its draft text.
        /// </summary>
        public EntryNoticeModel EntryNotice { get; set; } = new();
    }

    /// <summary>
    /// The anonymous view of the web-analytics config. Everything the SPA-side injector needs and nothing
    /// more — no other settings field rides along here.
    /// </summary>
    public class WebAnalyticsPublicModel
    {
        /// <summary>The provider, as a NAME ("None" | "Umami"), so the SPA contract does not depend on
        /// enum ordinals. Projected with .ToString() by hand, like CoolingOffMode above.</summary>
        public string Mode { get; set; } = WebAnalyticsMode.None.ToString();

        /// <summary>Bare hostname of the Umami install. Only meaningful when <see cref="Enabled"/>.</summary>
        public string? Host { get; set; }

        /// <summary>The Umami website UUID. Only meaningful when <see cref="Enabled"/>.</summary>
        public string? WebsiteId { get; set; }

        /// <summary>Consent requirement: <c>null</c> = fall back to the provider's own default; a non-null
        /// value is the instance owner's explicit override. The default is resolved by the injector, so
        /// the tri-state is passed through rather than flattened here.</summary>
        public bool? RequiresConsent { get; set; }

        /// <summary>
        /// The ONE boolean the SPA gates on: a provider is selected AND it has the values it needs.
        /// Computed server-side (WebAnalyticsPolicy.IsEnabled) so the client never re-derives the rule.
        /// False on a default instance — no beacon.
        /// </summary>
        public bool Enabled { get; set; }
    }
}
