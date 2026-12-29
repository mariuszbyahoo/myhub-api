using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Services.OpenAI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.ContentModeration
{
    /// <summary>
    /// Moderation via https://api.openai.com/v1/moderations (typed HttpClient). The content is first
    /// translated to English through the reusable <see cref="ITranslationService"/> seam (improves
    /// detection of non-English offensive text), then moderated.
    ///
    /// OpenAI's "sexual", "harassment", "violence", "self-harm" and
    /// "self-harm/intent" flags are TOLERATED — only <see cref="BlockedCategories"/> block a comment.
    /// Each OpenAI call has a per-attempt timeout and bounded retry (see <see cref="OpenAIRetryingSender"/>;
    /// config <c>OpenAI:RequestTimeoutSeconds</c>, <c>OpenAI:MaxRetries</c>, <c>OpenAI:RetryBaseDelayMilliseconds</c>),
    /// and the whole translate → moderate pipeline is capped by <c>OpenAI:CommentBudgetSeconds</c> (default 8 s, KAN-211).
    /// Fails OPEN on any transport/parse/HTTP error once retries are exhausted — 429 included (KAN-204;
    /// an OpenAI outage must not take down commenting) — and marks the result
    /// <see cref="ModerationResult.FailedOpen"/>. The only non-flag block is a translation refusal.
    /// NEVER logs the content body — only userId/categories upstream and category metadata here.
    ///
    /// The API key is resolved per call through <see cref="IOpenAIKeyProvider"/> (stored per-instance
    /// secret first, <c>OpenAI:ApiKey</c> configuration second) — absent → fails open, so build/test need
    /// no key. Config: <c>OpenAI:ModerationModel</c> (default omni-moderation-latest).
    /// </summary>
    public class OpenAIModerationService : IContentModerationService
    {
        private const string Endpoint = "https://api.openai.com/v1/moderations";

        private static readonly string[] BlockedCategories = new[]
        {
            "sexual/minors",
            "hate",
            "hate/threatening",
            "harassment/threatening",
            "violence/graphic",
            "illicit",
            "illicit/violent",
            "self-harm/instructions"
        };

        private readonly OpenAIRetryingSender _sender;
        private readonly ITranslationService _translation;
        private readonly IConfiguration _config;
        private readonly IOpenAIKeyProvider _keyProvider;
        private readonly ILogger<OpenAIModerationService> _logger;
        private readonly IMemoryCache? _cache;

        public OpenAIModerationService(
            HttpClient http,
            ITranslationService translation,
            IConfiguration config,
            IOpenAIKeyProvider keyProvider,
            ILogger<OpenAIModerationService> logger,
            IMemoryCache? cache = null)
        {
            _sender = new OpenAIRetryingSender(http, config, logger, "Moderation");
            _translation = translation;
            _config = config;
            _keyProvider = keyProvider;
            _logger = logger;
            CommentBudget = double.TryParse(config[CommentBudgetKey], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0
                ? TimeSpan.FromSeconds(s) : DefaultCommentBudget;
            // Optional so the existing unit tests can construct the service without a cache; in the app
            // DI always supplies the singleton IMemoryCache.
            _cache = cache;
        }

        /// <summary>Config key for the TOTAL time budget of one <see cref="CheckAsync"/> call (KAN-211).</summary>
        public const string CommentBudgetKey = "OpenAI:CommentBudgetSeconds";
        public static readonly TimeSpan DefaultCommentBudget = TimeSpan.FromSeconds(8);

        /// <summary>
        /// Total budget for the whole translate → moderate pipeline of one comment. The per-call timeout and
        /// retries (<see cref="OpenAIRetryingSender"/>) still apply but are cut short by this budget, so a
        /// provider that HANGS (rather than refusing the connection) cannot hold a comment POST for
        /// 2 calls × 3 attempts × 10 s. Exhausted → fail open, exactly like any other provider failure.
        /// </summary>
        public TimeSpan CommentBudget { get; }

        public async Task<ModerationResult> CheckAsync(string content, CancellationToken ct = default)
        {
            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budgetCts.CancelAfter(CommentBudget);
            var budget = budgetCts.Token;
            bool BudgetExhausted() => budget.IsCancellationRequested && !ct.IsCancellationRequested;

            try
            {
                var result = await CheckWithinBudgetAsync(content, budget);
                // Translation swallows its own failures (cancellation included) and returns the original
                // text, so the budget can expire without an exception reaching us — report it either way.
                if (result.FailedOpen && BudgetExhausted())
                    return LogBudgetExhausted();
                return result;
            }
            catch (OperationCanceledException) when (BudgetExhausted())
            {
                return LogBudgetExhausted();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Moderation] API unavailable after retries — failing open");
                return FailOpen;
            }
        }

        private ModerationResult LogBudgetExhausted()
        {
            _logger.LogWarning("[Moderation] total budget of {BudgetSeconds} s exhausted — failing open",
                CommentBudget.TotalSeconds);
            return FailOpen;
        }

        private async Task<ModerationResult> CheckWithinBudgetAsync(string content, CancellationToken ct)
        {
            var apiKey = await _keyProvider.GetApiKeyAsync(ct);
            var model = _config["OpenAI:ModerationModel"] ?? "omni-moderation-latest";

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _logger.LogWarning("[Moderation] no OpenAI API key resolved — failing open");
                return new ModerationResult(true, Array.Empty<string>());
            }

            // Translate to English first (via the reusable seam), so non-English offensive content is caught.
            var translated = await _translation.TranslateAsync(content, "English", ct);
            if (translated == ITranslationService.RefusedSentinel)
            {
                _logger.LogInformation("[Moderation] blocking comment — translation model refused the content");
                return new ModerationResult(false, new[] { "translation_refused" });
            }

            // Translation fails to the original text, cancellation included — if that used up the budget,
            // stop here instead of sending a moderation request that is already cancelled.
            ct.ThrowIfCancellationRequested();

            // Timeout + bounded retry on timeout/transport/5xx/429 (KAN-204). Once retries are exhausted
            // EVERY transient failure — 429 included — fails open: moderation is best-effort and must not
            // take posting down.
            using var resp = await _sender.SendAsync(() => BuildRequest(apiKey, model, translated), ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("[Moderation] API returned {StatusCode} after retries — failing open", resp.StatusCode);
                return FailOpen;
            }

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);

            if (!doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() == 0 ||
                !results[0].TryGetProperty("categories", out var cats))
            {
                _logger.LogWarning("[Moderation] response missing results[0].categories — failing open");
                return FailOpen;
            }

            var flagged = new List<string>();
            foreach (var cat in BlockedCategories)
            {
                if (cats.TryGetProperty(cat, out var v) && v.ValueKind == JsonValueKind.True)
                    flagged.Add(cat);
            }

            if (flagged.Count > 0)
            {
                _logger.LogInformation("[Moderation] content flagged: {Categories}", string.Join(",", flagged));
                return new ModerationResult(false, flagged);
            }

            return new ModerationResult(true, Array.Empty<string>());
        }

        /// <summary>Allowed WITHOUT having been moderated (provider failure after retries).</summary>
        private static readonly ModerationResult FailOpen = new(true, Array.Empty<string>(), FailedOpen: true);

        private static HttpRequestMessage BuildRequest(string apiKey, string model, string input)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(new { model, input })
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            return req;
        }

        /// <summary>Cache key + TTL for the status probe. Short enough that fixing the key shows up quickly,
        /// long enough that opening the admin panel doesn't call the provider on every render.</summary>
        public const string StatusCacheKey = "moderation-status";
        public static readonly TimeSpan StatusCacheTtl = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Live status for the admin indicator. Distinguishes the three ways this seam goes quiet:
        /// no key at all, a key the provider rejects (401/403), and provider unreachable. All three mean
        /// "not moderating" — the fail-open design makes them invisible everywhere else.
        ///
        /// <para>The probe deliberately sends a fixed BENIGN string, and never user content.</para>
        /// </summary>
        public async Task<ModerationStatus> GetStatusAsync(CancellationToken ct = default)
        {
            var model = _config["OpenAI:ModerationModel"] ?? "omni-moderation-latest";
            // The RESOLVED key — a key stored by the admin counts as configured exactly like the env one,
            // otherwise the badge would stay red on an instance that is in fact moderating.
            var apiKey = await _keyProvider.GetApiKeyAsync(ct);

            // No key is decided without a network call — and without caching, so wiring a key is
            // reflected on the next refresh rather than up to a TTL later.
            if (string.IsNullOrWhiteSpace(apiKey))
                return new ModerationStatus(ModerationStatus.Inactive, ModerationStatus.ReasonNoKey, model);

            if (_cache != null && _cache.TryGetValue<ModerationStatus>(StatusCacheKey, out var cached) && cached != null)
                return cached;

            var status = await ProbeAsync(apiKey, model, ct);
            _cache?.Set(StatusCacheKey, status, StatusCacheTtl);
            return status;
        }

        /// <summary>
        /// Probes a CANDIDATE key — one that has not been stored yet — so a write endpoint can refuse a
        /// key the provider rejects before persisting it. Reuses the exact probe path
        /// <see cref="GetStatusAsync"/> uses, so "will the badge go green?" is answered by the same code
        /// that later answers it, and deliberately does NOT read or write the status cache: the candidate
        /// is not the instance's key yet.
        /// </summary>
        public async Task<ModerationStatus> ProbeKeyAsync(string apiKey, CancellationToken ct = default)
        {
            var model = _config["OpenAI:ModerationModel"] ?? "omni-moderation-latest";

            if (string.IsNullOrWhiteSpace(apiKey))
                return new ModerationStatus(ModerationStatus.Inactive, ModerationStatus.ReasonNoKey, model);

            return await ProbeAsync(apiKey, model, ct);
        }

        /// <summary>
        /// Drops the cached probe result so the next status read re-probes. Called after the stored key
        /// changes — without it the admin badge would keep reporting the OLD key's health for up to
        /// <see cref="StatusCacheTtl"/> after a save, which reads as "my new key didn't work".
        /// </summary>
        public void InvalidateStatusCache() => _cache?.Remove(StatusCacheKey);

        private async Task<ModerationStatus> ProbeAsync(string apiKey, string model, CancellationToken ct)
        {
            try
            {
                // Per-call timeout, but a single attempt: the probe backs an admin UI read/write and must
                // answer quickly; "unreachable" for one transient blip is fine (5 min cache, re-probed).
                using var resp = await _sender.SendAsync(() => BuildRequest(apiKey, model, "ping"), ct, allowRetry: false);

                if (resp.IsSuccessStatusCode)
                    return new ModerationStatus(ModerationStatus.Active, null, model);

                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    _logger.LogWarning("[Moderation] status probe: provider rejected the key ({StatusCode})", resp.StatusCode);
                    return new ModerationStatus(ModerationStatus.Inactive, ModerationStatus.ReasonKeyRejected, model);
                }

                _logger.LogWarning("[Moderation] status probe: provider returned {StatusCode}", resp.StatusCode);
                return new ModerationStatus(ModerationStatus.Inactive, ModerationStatus.ReasonUnreachable, model);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Moderation] status probe failed — reporting unreachable");
                return new ModerationStatus(ModerationStatus.Inactive, ModerationStatus.ReasonUnreachable, model);
            }
        }

        /// <summary>
        /// English message shown to the user when a comment is blocked; one bullet per flagged category.
        /// </summary>
        public static string BuildUserMessage(IReadOnlyList<string> flaggedCategories)
        {
            return "Your comment cannot be posted for the following reasons:\n"
                + string.Join("\n", flaggedCategories.Select(cat => $"• {CategoryMessage(cat)}"));
        }

        private static string CategoryMessage(string category) => category switch
        {
            "sexual/minors"          => "Sexual content involving minors is strictly prohibited.",
            "hate"                   => "The comment contains hate speech (racism, discrimination).",
            "hate/threatening"       => "The comment contains hate-motivated threats.",
            "harassment/threatening" => "The comment contains threats against another person.",
            "violence/graphic"       => "The comment contains graphic depictions of violence.",
            "illicit"                => "The comment contains instructions for committing a crime.",
            "illicit/violent"        => "The comment contains instructions involving violence or weapons.",
            "self-harm/instructions" => "The comment contains content encouraging self-harm.",
            "rate_limit"             => "Moderation is temporarily unavailable. Please try again shortly.",
            "translation_refused"    => "The comment contains disallowed content and cannot be posted.",
            _                        => "The comment violates the site rules."
        };
    }
}
