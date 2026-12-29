using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// Translates text to a target language via a chat-completion model. EXTRACTED from the moderation
    /// path (dev had it inline/private) so the SAME OpenAI wiring — typed HttpClient, OpenAI:ApiKey config,
    /// chat-completions call — backs future DB-content (i18n) translation. This is the reusable seam a
    /// translation feature plugs into (implement/decorate this interface; no moderation coupling).
    ///
    /// Implementations MUST fail to the ORIGINAL text on transport/parse error (never throw), and MUST NOT
    /// log the content body. When the model REFUSES to translate, they return <see cref="RefusedSentinel"/>
    /// so a moderation caller can treat a refusal as disallowed content rather than passing it through.
    /// </summary>
    public interface ITranslationService
    {
        /// <summary>Returned when the model refuses to translate the input.</summary>
        public const string RefusedSentinel = "__TRANSLATION_REFUSED__";

        /// <summary>
        /// Translate <paramref name="text"/> to <paramref name="targetLanguage"/> (e.g. "English").
        /// Returns the translation, the original text on any error, or <see cref="RefusedSentinel"/> on refusal.
        /// </summary>
        Task<string> TranslateAsync(string text, string targetLanguage, CancellationToken ct = default);
    }
}
