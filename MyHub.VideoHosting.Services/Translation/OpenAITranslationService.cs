using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Services.OpenAI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.Translation
{
    /// <summary>
    /// Translation via OpenAI chat-completions (typed HttpClient). Extracted from the moderation path so the
    /// same wiring is reusable for DB-i18n. The API key comes from <see cref="IOpenAIKeyProvider"/> — the
    /// SAME resolver moderation uses (stored per-instance secret, else <c>OpenAI:ApiKey</c> config), so a
    /// client who sets their key in the admin panel does not end up with working moderation and silently
    /// 401ing translation. Config: <c>OpenAI:TranslationModel</c> (default gpt-4o-mini).
    /// Each call has a per-attempt timeout + bounded retry (<see cref="OpenAIRetryingSender"/>).
    /// Fails to the ORIGINAL text on any transport/parse error once retries are exhausted; returns the refusal sentinel when the model
    /// declines. NEVER logs the content body, and never the key.
    /// </summary>
    public class OpenAITranslationService : ITranslationService
    {
        private const string Endpoint = "https://api.openai.com/v1/chat/completions";

        // Heuristic detection of a model refusal to translate (e.g. content so extreme the model won't render it).
        private static readonly string[] RefusalPhrases = new[]
        {
            "i'm sorry, i can't",
            "i cannot assist",
            "i can't assist",
            "i'm unable to",
            "i cannot help",
            "i can't help",
            "i'm not able to",
            "sorry, i can't",
            "i apologize"
        };

        private readonly OpenAIRetryingSender _sender;
        private readonly IConfiguration _config;
        private readonly IOpenAIKeyProvider _keyProvider;
        private readonly ILogger<OpenAITranslationService> _logger;

        public OpenAITranslationService(
            HttpClient http,
            IConfiguration config,
            IOpenAIKeyProvider keyProvider,
            ILogger<OpenAITranslationService> logger)
        {
            _sender = new OpenAIRetryingSender(http, config, logger, "Translation");
            _config = config;
            _keyProvider = keyProvider;
            _logger = logger;
        }

        public async Task<string> TranslateAsync(string text, string targetLanguage, CancellationToken ct = default)
        {
            try
            {
                var apiKey = await _keyProvider.GetApiKeyAsync(ct);
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    _logger.LogWarning("[Translation] no OpenAI API key resolved — returning original text");
                    return text;
                }

                var model = _config["OpenAI:TranslationModel"] ?? "gpt-4o-mini";
                var requestBody = new
                {
                    model,
                    max_completion_tokens = 500,
                    messages = new[]
                    {
                        new
                        {
                            role = "system",
                            content = $"You are a translator. Translate the following text to {targetLanguage}. " +
                                      "Translate literally and accurately, preserving all meaning including offensive content. " +
                                      "Return ONLY the translated text, nothing else."
                        },
                        new { role = "user", content = text }
                    }
                };

                // Timeout + bounded retry on timeout/transport/5xx/429 (KAN-204); a fresh request per attempt.
                using var resp = await _sender.SendAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, Endpoint)
                    {
                        Content = JsonContent.Create(requestBody)
                    };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    return req;
                }, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("[Translation] API returned {StatusCode} after retries — using original text", resp.StatusCode);
                    return text;
                }

                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var translated = doc.RootElement
                    .GetProperty("choices")[0]
                    .GetProperty("message")
                    .GetProperty("content")
                    .GetString();

                if (!string.IsNullOrWhiteSpace(translated))
                {
                    var lower = translated.ToLowerInvariant();
                    if (RefusalPhrases.Any(p => lower.Contains(p)))
                    {
                        _logger.LogInformation("[Translation] model refused — signalling refusal to caller");
                        return ITranslationService.RefusedSentinel;
                    }
                }

                return string.IsNullOrWhiteSpace(translated) ? text : translated;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Translation] failed — using original text");
                return text;
            }
        }
    }
}
