using Microsoft.AspNetCore.Localization;

namespace MyHub.VideoHosting.API.Utils
{
    /// <summary>
    /// Picks the language of texts and emails from Accept-Language. Matches on the primary subtag, so "pl" selects pl-PL
    /// (the framework's own provider does not map a neutral language to a specific culture). Only the UI culture
    /// follows the header: number and date handling keeps the default culture.
    /// </summary>
    public sealed class AcceptLanguageUiCultureProvider : RequestCultureProvider
    {
        public override Task<ProviderCultureResult?> DetermineProviderCultureResult(HttpContext httpContext)
        {
            var options = Options ?? throw new InvalidOperationException("Set Options to the RequestLocalizationOptions this provider belongs to.");
            var ranges = httpContext.Request.GetTypedHeaders().AcceptLanguage
                .Where(range => (range.Quality ?? 1) > 0)
                .OrderByDescending(range => range.Quality ?? 1);   // stable: equal qualities keep the sender's order
            foreach (var range in ranges)
            {
                var language = range.Value.ToString().Split('-')[0];
                var match = options.SupportedUICultures?.FirstOrDefault(culture =>
                    string.Equals(culture.TwoLetterISOLanguageName, language, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    return Task.FromResult<ProviderCultureResult?>(new(options.DefaultRequestCulture.Culture.Name, match.Name));
            }
            return NullProviderCultureResult;
        }
    }
}
