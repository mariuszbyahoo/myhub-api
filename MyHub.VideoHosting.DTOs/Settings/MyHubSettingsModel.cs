using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// The typed per-instance settings model, serialized to/from the single jsonb Data column of the
    /// MyHubSettings singleton row. Pattern: typed C# model ⇄ JSON (NOT typed columns, NOT a key-value
    /// bag). Adding a setting = a new property here — NO schema migration. Every consumer reads this via
    /// ISettingsService (the sole owner); nothing binds to the columns directly.
    /// </summary>
    public class MyHubSettingsModel
    {
        /// <summary>Whether the Calendly "Book a call" integration is enabled. Default false (off).</summary>
        public bool CalendlyEnabled { get; set; } = false;

        /// <summary>
        /// GLOBAL master switch for video comments. Default TRUE (on) — an existing instance that has
        /// never touched this setting keeps commenting enabled. Effective state for a given video is
        /// <c>CommentsEnabled &amp;&amp; video.CommentsEnabled</c>; the API enforces it on POST, the client
        /// only mirrors it. Lives here (jsonb model) rather than as a column, so it needs no migration.
        /// </summary>
        public bool CommentsEnabled { get; set; } = true;

        /// <summary>One-time guard: set true after the startup content seed has applied the /showcase
        /// marketing copy once, so it never re-applies (never clobbers later editor edits). Not user-facing.</summary>
        public bool ShowcaseSeededV1 { get; set; } = false;

        /// <summary>One-time guard for the "about" engine page migration (L3f) — same semantics as
        /// <see cref="ShowcaseSeededV1"/>: applied once, never clobbers later editor edits.</summary>
        public bool AboutSeededV1 { get; set; } = false;

        /// <summary>Which version of <c>AboutContentSeed</c> produced the about page: 0 = seeded before versions were
        /// recorded (the product-marketing page), or not seeded. Informational: the seed itself is guarded by
        /// <see cref="AboutSeededV1"/> and never replaces an existing page.</summary>
        public int AboutSeedVersion { get; set; } = 0;

        /// <summary>
        /// How this instance honours the statutory withdrawal right for ONE-TIME content purchases.
        /// Default <see cref="Settings.CoolingOffMode.None"/> — cooling-off is OPT-IN: most instances sell
        /// outside the EU, and a brand-new instance must not silently withhold paid content for 14 days.
        /// An owner selling to EU consumers turns on <see cref="Settings.CoolingOffMode.DelayedAccess"/>
        /// or <see cref="Settings.CoolingOffMode.ImmediateWithWaiver"/> from the admin panel. Enforced
        /// SERVER-SIDE via Entitlement.AccessFromUtc (see CoolingOffPolicy); the SPA only mirrors it.
        /// </summary>
        public CoolingOffMode CoolingOffMode { get; set; } = CoolingOffMode.None;

        /// <summary>
        /// Length of the cooling-off window in days. Drives the delayed entitlement start AND the
        /// deferred subscription schedule. A zero/negative value is clamped back to the statutory 14 by
        /// CoolingOffPolicy.NormalizeDays rather than silently disabling the protection. (The literal
        /// default is repeated here because Contracts references DTOs, not the reverse — the two are
        /// pinned together by CoolingOffTests.)
        /// </summary>
        public int CoolingOffDays { get; set; } = 14;

        /// <summary>One-time guard: set true once the startup seed has materialised the cooling-off
        /// defaults into the stored settings row. Same semantics as <see cref="ShowcaseSeededV1"/> —
        /// applied once, never clobbers a later admin edit. Not user-facing.</summary>
        public bool CoolingOffSeededV1 { get; set; } = false;

        /// <summary>The <c>seedVersion</c> of the per-instance settings seed file last applied at startup
        /// (InstanceSettingsSeeder). 0 = never applied. The file re-applies only when its version is HIGHER,
        /// so between bumps an admin edit made in the panel wins. Versioned rather than a SeededV1 bool
        /// because the file is per-instance deploy data an operator raises, not a one-off code migration.
        /// Not user-facing.</summary>
        public int InstanceSeedVersion { get; set; } = 0;

        /// <summary>
        /// Which web-analytics provider this instance runs. Default
        /// <see cref="Settings.WebAnalyticsMode.None"/> — INERT: no beacon, no third-party script, no
        /// behaviour change, both on a fresh instance and on any instance that never touched the setting.
        /// Provisioning sets Umami explicitly later; the code default stays None (the KAN-37 lesson).
        /// The tag itself is injected SPA-side at runtime from GET /Settings/public — nothing server-side
        /// emits it.
        /// </summary>
        public WebAnalyticsMode WebAnalyticsMode { get; set; } = WebAnalyticsMode.None;

        /// <summary>The Umami host as a BARE hostname — e.g. <c>stats.example.com</c>, no scheme, no path.
        /// Validated on the PUT /Settings path (WebAnalyticsPolicy); never silently coerced.</summary>
        public string? WebAnalyticsHost { get; set; }

        /// <summary>The Umami website UUID, canonical hyphenated form. Validated on write.</summary>
        public string? WebAnalyticsWebsiteId { get; set; }

        /// <summary>
        /// Whether the beacon must wait for cookie consent. <c>null</c> means "use the provider's own
        /// default" — a non-null value is the per-instance OVERRIDE. Nullable on purpose: the tri-state
        /// distinguishes "the operator has an opinion" from "nobody has said", which a bare bool cannot,
        /// and the provider default is resolved where the beacon is injected (milestone B), not here.
        /// </summary>
        public bool? WebAnalyticsRequiresConsent { get; set; }

        /// <summary>
        /// The languages this instance publishes authored content in — lowercase ISO 639-1 codes. Every
        /// <c>LocalizedText</c> must carry all of them before it can be saved, which is what makes
        /// "half the audience reads the wrong language" impossible to ship by accident.
        ///
        /// <para>
        /// Defaults to <c>["en", "pl"]</c>: this is a Polish product sold to a Polish-and-English audience,
        /// and an instance that has never touched the setting should get the bilingual behaviour the
        /// feature exists for rather than a silently monolingual one. Lives here (jsonb model) rather than
        /// as a column, so it needs NO migration — the KAN-62 pattern.
        /// </para>
        /// <para>
        /// Validated on the PUT /Settings path (<c>LanguagePolicy</c>): non-empty, every entry a lowercase
        /// ISO 639-1 code, no duplicates. Never silently coerced.
        /// </para>
        /// </summary>
        public string[] SupportedLanguages { get; set; } = new[] { "en", "pl" };

        /// <summary>
        /// The language a reader falls back to when the one they asked for was never authored — and the
        /// language the announcements migration wrapped every pre-existing row as. Must be a member of
        /// <see cref="SupportedLanguages"/>; validated on write.
        ///
        /// <para>
        /// Default <c>"en"</c>. It is the fallback, not a preference: it decides what a Polish reader sees
        /// when a notice has no Polish text yet, which beats showing them an empty modal.
        /// </para>
        /// </summary>
        public string DefaultLanguage { get; set; } = "en";

        /// <summary>
        /// Per-instance branding: identity assets, theme preset, design-token overrides, layout variants and
        /// copy overrides. Defaults reproduce today's appearance exactly, so an instance that never touched
        /// it renders unchanged. Validated on the PUT /Settings path (<see cref="BrandingPolicy"/>) — token
        /// and asset values reach the DOM — and projected whole onto GET /Settings/public.
        /// </summary>
        public BrandingModel Branding { get; set; } = new();

        /// <summary>
        /// The entry notice: a screen a visitor must acknowledge before reaching the site. Default disabled,
        /// so an instance that never touched it is unchanged. NOT age verification — see
        /// <see cref="EntryNoticeModel"/>. Validated on the PUT /Settings path (<see cref="EntryNoticePolicy"/>)
        /// — its text reaches the DOM — and projected onto GET /Settings/public.
        /// </summary>
        public EntryNoticeModel EntryNotice { get; set; } = new();
    }

    /// <summary>Shared System.Text.Json options for settings/section-engine model ⇄ JSON storage, so the
    /// on-disk shape is consistent (camelCase, case-insensitive). Reused by IPageService later.</summary>
    public static class SettingsJson
    {
        public static readonly JsonSerializerOptions Options = BuildOptions();

        private static JsonSerializerOptions BuildOptions()
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            // Enums as NAMES, not ordinals: the settings blob is long-lived data an operator may read or
            // hand-edit, and a name survives someone reordering an enum member (an ordinal silently
            // becomes a different mode). Reading is case-insensitive, and an unknown/missing value falls
            // back to the property default (see MyHubSettingsModel.CoolingOffMode = None — cooling-off is
            // opt-in; the instance owner enables a mode from the admin panel).
            options.Converters.Add(new JsonStringEnumConverter());
            return options;
        }
    }
}
