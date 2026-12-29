using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// The per-instance branding slice of <see cref="MyHubSettingsModel"/>: site identity assets, the theme
    /// preset, design-token overrides, the layout variants and per-instance copy overrides. Lives in the
    /// jsonb settings blob like every other setting, so it needs NO migration.
    ///
    /// <para>
    /// Every default reproduces today's appearance exactly — preset "MyHub", no overrides, Sidebar / Grid /
    /// Full / Comfortable — so an instance that has never touched branding (or a fresh one) renders
    /// byte-identical to before this slice existed.
    /// </para>
    /// <para>
    /// Public by nature: everything here ends up in the rendered page, so the whole slice is projected onto
    /// the anonymous GET /Settings/public. Token and asset values reach the DOM, which is why the PUT path
    /// validates them (<see cref="BrandingPolicy"/>) — that validation is a security boundary.
    /// </para>
    /// </summary>
    public class BrandingModel
    {
        /// <summary>Display name of the site. <c>null</c> = the preset's own name.</summary>
        public string? SiteName { get; set; }

        /// <summary>Logo asset — absolute https:// on this instance's own R2/CDN host, or a relative path.</summary>
        public string? LogoUrl { get; set; }

        /// <summary>Favicon asset. Same origin rule as <see cref="LogoUrl"/>.</summary>
        public string? FaviconUrl { get; set; }

        /// <summary>Home-screen icon (apple-touch-icon). Same origin rule as <see cref="LogoUrl"/>.</summary>
        public string? AppleTouchIconUrl { get; set; }

        /// <summary>Open Graph share image. Same origin rule as <see cref="LogoUrl"/>.</summary>
        public string? OgImageUrl { get; set; }

        /// <summary>Hero background image. Same origin rule as <see cref="LogoUrl"/>.</summary>
        public string? HeroImageUrl { get; set; }

        /// <summary>Narrow crop of the hero for phones. <c>null</c> = <see cref="HeroImageUrl"/> everywhere.
        /// Same origin rule as <see cref="LogoUrl"/>.</summary>
        public string? HeroImageMobileUrl { get; set; }

        /// <summary>
        /// The language the SPA STARTS in, a lowercase ISO 639-1 code. <c>null</c> = English, as before this
        /// field existed. Not <see cref="MyHubSettingsModel.DefaultLanguage"/>: that one is the fallback for
        /// authored content and stays admin-only.
        /// </summary>
        public string? DefaultLanguage { get; set; }

        /// <summary>Name of the preset in the SPA's preset registry. Default "MyHub" — today's navy + gold.</summary>
        public string ThemePreset { get; set; } = DefaultThemePreset;

        /// <summary>
        /// Design-token overrides layered on top of the preset: canonical name (<c>--c-*</c> or <c>--font-*</c>) → CSS value,
        /// e.g. <c>"--c-gold" → "#7c3aed"</c>. Only whitelisted names and value shapes are accepted on write
        /// (<see cref="BrandingPolicy"/>). Empty by default — the preset renders unmodified.
        /// </summary>
        public Dictionary<string, string> TokenOverrides { get; set; } = new();

        /// <summary>The layout variants. Defaults reproduce today's layout.</summary>
        public LayoutModel Layout { get; set; } = new();

        /// <summary>The footer's call to action. <c>null</c>, or a footer without a
        /// <see cref="FooterModel.Cta"/>, = no call to action.</summary>
        public FooterModel? Footer { get; set; }

        /// <summary>Per-instance copy overrides: i18n key → value. <c>null</c> = no overrides.</summary>
        public Dictionary<string, string>? StringOverrides { get; set; }

        /// <summary>The preset every instance ran before branding existed.</summary>
        public const string DefaultThemePreset = "MyHub";
    }

    /// <summary>Per-instance footer. Legal links are always there; only the call to action is configurable.</summary>
    public class FooterModel
    {
        public FooterCta? Cta { get; set; }
    }

    /// <summary>A text and the absolute http(s) address it links to (<see cref="BrandingPolicy"/> checks both).</summary>
    public class FooterCta
    {
        public string Text { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }

    /// <summary>The layout variants the SPA switches between. Every default is today's layout.</summary>
    public class LayoutModel
    {
        public NavVariant Nav { get; set; } = NavVariant.Sidebar;
        public LibraryVariant Library { get; set; } = LibraryVariant.Grid;
        public HeroVariant Hero { get; set; } = HeroVariant.Full;
        public Density Density { get; set; } = Density.Comfortable;
        /// <summary>False hides the course catalogue (nav entry and /collections screens). Presentation only: the
        /// collections API stays public and playback rights do not change.</summary>
        public bool ShowCourses { get; set; } = true;
    }

    // Every layout enum carries a TYPE-LEVEL name converter — the KAN-43 lesson (see WebAnalyticsMode for the
    // full story). Program.cs registers a bare AddControllers(), so without the attribute MVC puts an ORDINAL
    // on the wire while the SPA compares NAMES, and the layout silently falls back to its default.

    /// <summary>Primary navigation placement.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<NavVariant>))]
    public enum NavVariant
    {
        /// <summary>DEFAULT — today's left sidebar.</summary>
        Sidebar = 0,
        Topbar = 1
    }

    /// <summary>How the video library is laid out.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<LibraryVariant>))]
    public enum LibraryVariant
    {
        /// <summary>DEFAULT — today's tile grid.</summary>
        Grid = 0,
        List = 1,
        Masonry = 2
    }

    /// <summary>The landing hero treatment.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<HeroVariant>))]
    public enum HeroVariant
    {
        /// <summary>DEFAULT — today's full-height hero.</summary>
        Full = 0,
        Compact = 1,
        None = 2
    }

    /// <summary>Spacing density.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<Density>))]
    public enum Density
    {
        /// <summary>DEFAULT — today's spacing.</summary>
        Comfortable = 0,
        Compact = 1
    }
}
