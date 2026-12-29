using System.Globalization;
using MyHub.VideoHosting.API.Utils.JsonStringLocalizer;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // i18n Phase A — root cause #1 lock. JsonStringLocalizer MUST resolve the resource file + value from
    // CultureInfo.CurrentUICulture (en-US -> English, pl-PL -> Polish); it previously hardcoded pl-PL, so
    // every page rendered Polish regardless of culture. These tests fail if the localizer ever silently
    // regresses to always-Polish, drops the en-US fallback, or loses a corrected typo key.
    //
    // The localizer resolves "Resources/{culture}.json" relative to the CURRENT DIRECTORY (as it does in
    // the deployed container, WORKDIR=/app with Resources copied alongside). The API's Resources/*.json
    // flow into this test project's output, so each test pins CWD to the test assembly dir before running.
    // Tests share one class => xUnit runs them sequentially, so the CWD swap can't race another test.
    public class LocalizationTests
    {
        private static IDistributedCache NewCache() =>
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));

        private static string Resolve(string culture, string key)
        {
            var prevCulture = CultureInfo.CurrentUICulture;
            var prevCwd = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(AppContext.BaseDirectory);
                CultureInfo.CurrentUICulture = new CultureInfo(culture);
                return new JsonStringLocalizer(NewCache())[key].Value;
            }
            finally
            {
                Directory.SetCurrentDirectory(prevCwd);
                CultureInfo.CurrentUICulture = prevCulture;
            }
        }

        private static Microsoft.Extensions.Localization.LocalizedString ResolveFull(string culture, string key)
        {
            var prevCulture = CultureInfo.CurrentUICulture;
            var prevCwd = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(AppContext.BaseDirectory);
                CultureInfo.CurrentUICulture = new CultureInfo(culture);
                return new JsonStringLocalizer(NewCache())[key];
            }
            finally
            {
                Directory.SetCurrentDirectory(prevCwd);
                CultureInfo.CurrentUICulture = prevCulture;
            }
        }

        [Theory]
        [InlineData("en-US", "RememberMe", "Remember me")]
        [InlineData("pl-PL", "RememberMe", "Zapamiętaj mnie")]
        [InlineData("en-US", "Password", "Password")]
        [InlineData("pl-PL", "Password", "Hasło")]
        // The key keeps its old spelling; only the English value is corrected.
        [InlineData("en-US", "ApparmentNo", "Apartment no")]
        public void Resolves_value_per_current_ui_culture(string culture, string key, string expected)
        {
            Assert.Equal(expected, Resolve(culture, key));
        }

        // An unknown culture (no {culture}.json, no parent match) must fall back to en-US English —
        // never throw, never Polish. Guards the FallbackCulture branch that keeps English the default.
        [Fact]
        public void Unknown_culture_falls_back_to_english()
        {
            Assert.Equal("Remember me", Resolve("de-DE", "RememberMe"));
        }

        // The renamed typo keys must resolve to a real value, never leak the raw key name to the UI.
        // (RecovereyCodes -> RecoveryCodes, CoinfirmAccountTxt3 -> ConfirmAccountTxt3.)
        [Theory]
        [InlineData("RecoveryCodes")]
        [InlineData("ConfirmAccountTxt3")]
        public void Corrected_typo_keys_resolve_and_do_not_leak(string key)
        {
            var s = ResolveFull("en-US", key);
            Assert.False(s.ResourceNotFound, $"'{key}' missing — typo rename or coverage incomplete");
            Assert.NotEqual(key, s.Value);
        }
    }
}
