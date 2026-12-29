using System.Globalization;
using Microsoft.AspNetCore.Localization;

namespace MyHub.VideoHosting.API.Utils
{
    /// <summary>The UI cultures with a resource file in Resources/. The first one is the default.</summary>
    public static class UiCultures
    {
        public static readonly string[] Supported = { "en-US", "pl-PL" };

        /// <summary>The supported culture for an ISO 639-1 code ("pl" → pl-PL); the default one when there is none.</summary>
        public static CultureInfo For(string? language) =>
            Supported.Select(CultureInfo.GetCultureInfo)
                .FirstOrDefault(c => string.Equals(c.TwoLetterISOLanguageName, language?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? CultureInfo.GetCultureInfo(Supported[0]);

        /// <summary>
        /// The language the client asked for (culture cookie or Accept-Language), as an ISO 639-1 code. Null when it
        /// named none we support, so the caller can tell a choice from the default.
        /// </summary>
        public static string? Requested(HttpContext? context)
        {
            var feature = context?.Features.Get<IRequestCultureFeature>();
            return feature?.Provider == null ? null : feature.RequestCulture.UICulture.TwoLetterISOLanguageName;
        }
    }
}
