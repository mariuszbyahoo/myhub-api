using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using MyHub.VideoHosting.DTOs.Settings;

namespace MyHub.VideoHosting.DTOs.Localization
{
    /// <summary>
    /// What a valid per-instance language configuration is, and how a requested language is resolved
    /// against it. Pure functions over <see cref="MyHubSettingsModel"/> — no HTTP, no DB — so the settings
    /// controller, the announcement controllers and the tests read ONE rule instead of three
    /// re-implementations that drift. Mirrors the <see cref="WebAnalyticsPolicy"/>/CoolingOffPolicy shape.
    /// </summary>
    public static class LanguagePolicy
    {
        /// <summary>Machine-readable 400 code for an empty <c>SupportedLanguages</c>. The admin SPA
        /// surfaces <c>body.code</c>, so these strings are a CONTRACT — renaming one silently turns a
        /// specific field error into a generic failure in the panel.</summary>
        public const string LanguagesRequiredCode = "supported-languages-required";

        /// <summary>Machine-readable 400 code for an entry that is not a lowercase ISO 639-1 code.</summary>
        public const string LanguageCodeInvalidCode = "language-code-invalid";

        /// <summary>Machine-readable 400 code for a default that is not one of the supported languages.</summary>
        public const string DefaultLanguageNotSupportedCode = "default-language-not-supported";

        /// <summary>
        /// The fallback used when the settings row has nothing usable — the same literal as
        /// <see cref="MyHubSettingsModel.DefaultLanguage"/>'s initializer. Repeated rather than referenced
        /// because a settings blob is jsonb an operator can hand-edit, so "configured but blank" is
        /// reachable without passing through the controller and must still resolve to something.
        /// </summary>
        public const string FallbackLanguage = "en";

        // ISO 639-1 is exactly two letters. LOWERCASE is required rather than coerced: the code is a jsonb
        // KEY, and accepting "EN" here would put a second spelling of the same language into storage that
        // every reader would then have to know about. (LocalizedText reads case-insensitively as a
        // defence against hand-edits; that is a different job from deciding what a valid setting is.)
        private static readonly Regex Iso6391 = new("^[a-z]{2}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// Validates the language slice of a settings model on the WRITE path. Returns the machine-readable
        /// error code, or null when the slice is acceptable. Nothing is coerced: an operator who typed
        /// <c>"EN"</c> must see the refusal, not have it silently rewritten behind their back.
        /// </summary>
        public static string? Validate(MyHubSettingsModel model)
        {
            if (model == null) return null;

            var languages = model.SupportedLanguages;
            // An instance with no languages can publish nothing at all — every LocalizedText would be
            // vacuously complete and every read would fall through to whatever a hand-edit left behind.
            if (languages == null || languages.Length == 0) return LanguagesRequiredCode;
            if (languages.Any(l => !IsValidCode(l))) return LanguageCodeInvalidCode;
            // Duplicates would make "every configured language is present" ambiguous to count, and are
            // always a typo rather than an intent.
            if (languages.Distinct(StringComparer.Ordinal).Count() != languages.Length) return LanguageCodeInvalidCode;

            if (!IsValidCode(model.DefaultLanguage)) return LanguageCodeInvalidCode;
            // The default is what every read falls back to, so a default outside the supported set would
            // point the fallback at a language nothing is ever authored in.
            if (!languages.Contains(model.DefaultLanguage, StringComparer.Ordinal)) return DefaultLanguageNotSupportedCode;

            return null;
        }

        /// <summary>TRUE when <paramref name="code"/> is a lowercase two-letter ISO 639-1 code.</summary>
        public static bool IsValidCode(string? code)
            => !string.IsNullOrWhiteSpace(code) && Iso6391.IsMatch(code);

        /// <summary>Lowercase and trim, so a language code from a query string or a hand-edited jsonb key
        /// compares against the configured set.</summary>
        public static string NormalizeCode(string? code)
            => (code ?? string.Empty).Trim().ToLowerInvariant();

        /// <summary>
        /// The languages this instance publishes, defensively cleaned. Deliberately NOT redundant with
        /// <see cref="Validate"/>: Validate guards the PUT path, but the settings blob is jsonb that
        /// provisioning writes directly, so a garbage list is reachable without passing through the
        /// controller — and every read surface still has to answer something.
        /// </summary>
        public static IReadOnlyList<string> SupportedLanguages(MyHubSettingsModel? model)
        {
            var languages = (model?.SupportedLanguages ?? Array.Empty<string>())
                .Where(IsValidCode)
                .Select(NormalizeCode)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return languages.Count > 0 ? languages : new List<string> { DefaultLanguage(model) };
        }

        /// <summary>
        /// The language every read falls back to. Same defensive reasoning as
        /// <see cref="SupportedLanguages"/>: a blank or malformed setting resolves to
        /// <see cref="FallbackLanguage"/> rather than to the empty string, which would make every fallback
        /// miss.
        /// </summary>
        public static string DefaultLanguage(MyHubSettingsModel? model)
            => IsValidCode(model?.DefaultLanguage) ? NormalizeCode(model!.DefaultLanguage) : FallbackLanguage;

        /// <summary>
        /// The language to SERVE for a request that asked for <paramref name="requested"/>. An unsupported
        /// or absent request resolves to the instance default rather than being refused — the reader
        /// surfaces this backs are transient and authenticated, and a 400 there would break a popup over a
        /// query string typo.
        /// </summary>
        public static string ResolveRequested(MyHubSettingsModel? model, string? requested)
        {
            var normalized = NormalizeCode(requested);
            return SupportedLanguages(model).Contains(normalized, StringComparer.Ordinal)
                ? normalized
                : DefaultLanguage(model);
        }
    }
}
