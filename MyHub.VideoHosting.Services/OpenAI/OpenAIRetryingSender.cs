using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.OpenAI
{
    /// <summary>
    /// Per-call timeout + bounded retry for the OpenAI HTTP calls (moderation and translation). Hand-rolled
    /// on purpose: the solution does not reference Microsoft.Extensions.Http.Resilience / Polly, and adding a
    /// package for one small loop is not worth it.
    ///
    /// <para>Policy (KAN-204):</para>
    /// <list type="bullet">
    /// <item>Each attempt is bounded by <c>OpenAI:RequestTimeoutSeconds</c> (default 10 s).</item>
    /// <item>Up to <c>OpenAI:MaxRetries</c> retries (default 2, i.e. at most 3 attempts) on a timeout, a
    /// transport error (<see cref="HttpRequestException"/>), any 5xx and a 429.</item>
    /// <item>Backoff is exponential from <c>OpenAI:RetryBaseDelayMilliseconds</c> (default 500 ms) plus
    /// random jitter of up to one base delay. A <c>Retry-After</c> header, when present, replaces the
    /// computed delay; every delay is capped at 5 s.</item>
    /// <item>Other status codes (400, 401, 403, ...) are not retried — they will not get better.</item>
    /// <item>Cancellation of the CALLER's token is never retried and propagates as-is.</item>
    /// </list>
    ///
    /// <para>After the last attempt the final response is returned (possibly non-success — the caller
    /// decides what a failure means), or the final timeout/transport exception is rethrown. A timeout
    /// surfaces as <see cref="TimeoutException"/>. Nothing here logs request content or headers, so neither
    /// comment text nor the API key can reach the log.</para>
    /// </summary>
    public sealed class OpenAIRetryingSender
    {
        public const string TimeoutKey = "OpenAI:RequestTimeoutSeconds";
        public const string MaxRetriesKey = "OpenAI:MaxRetries";
        public const string BaseDelayKey = "OpenAI:RetryBaseDelayMilliseconds";

        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
        public const int DefaultMaxRetries = 2;
        public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromMilliseconds(500);
        public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

        private readonly HttpClient _http;
        private readonly ILogger _logger;
        private readonly string _tag;

        public TimeSpan Timeout { get; }
        public int MaxRetries { get; }
        public TimeSpan BaseDelay { get; }

        public OpenAIRetryingSender(HttpClient http, IConfiguration config, ILogger logger, string tag)
        {
            _http = http;
            _logger = logger;
            _tag = tag;

            Timeout = ReadSeconds(config[TimeoutKey]) is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
            MaxRetries = int.TryParse(config[MaxRetriesKey], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) && r >= 0
                ? r : DefaultMaxRetries;
            BaseDelay = double.TryParse(config[BaseDelayKey], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && ms >= 0
                ? TimeSpan.FromMilliseconds(ms) : DefaultBaseDelay;
        }

        private static TimeSpan? ReadSeconds(string? raw) =>
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? TimeSpan.FromSeconds(s) : null;

        /// <summary>
        /// Sends a request built fresh by <paramref name="requestFactory"/> for every attempt (an
        /// <see cref="HttpRequestMessage"/> cannot be sent twice). <paramref name="allowRetry"/> = false keeps the
        /// per-attempt timeout but makes a single attempt (used by the admin status probe, which must answer fast).
        /// </summary>
        public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct, bool allowRetry = true)
        {
            for (var attempt = 0; ; attempt++)
            {
                var isLast = !allowRetry || attempt >= MaxRetries;
                TimeSpan? retryAfter = null;
                string failure;

                using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    attemptCts.CancelAfter(Timeout);
                    using var req = requestFactory();
                    try
                    {
                        // ResponseHeadersRead is NOT used: the default buffers the body inside the timeout,
                        // so a provider that stalls mid-body is also bounded by the per-attempt timeout.
                        var resp = await _http.SendAsync(req, attemptCts.Token);
                        if (!IsTransient(resp.StatusCode) || isLast)
                            return resp;

                        failure = ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture);
                        retryAfter = ReadRetryAfter(resp);
                        resp.Dispose();
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Our per-attempt timer fired, not the caller.
                        if (isLast)
                            throw new TimeoutException($"OpenAI call timed out after {Timeout.TotalSeconds:0.###} s ({attempt + 1} attempt(s))");
                        failure = "timeout";
                    }
                    catch (HttpRequestException ex) when (!isLast)
                    {
                        failure = "transport:" + (ex.HttpRequestError.ToString());
                    }
                }

                var delay = ComputeDelay(attempt, retryAfter);
                _logger.LogInformation("[{Tag}] OpenAI attempt {Attempt} failed ({Failure}) — retrying in {DelayMs} ms",
                    _tag, attempt + 1, failure, (int)delay.TotalMilliseconds);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct);
            }
        }

        private static bool IsTransient(HttpStatusCode code) =>
            code == HttpStatusCode.TooManyRequests || (int)code >= 500;

        private static TimeSpan? ReadRetryAfter(HttpResponseMessage resp)
        {
            var ra = resp.Headers.RetryAfter;
            if (ra == null) return null;
            if (ra.Delta is { } delta) return delta;
            if (ra.Date is { } date) return date - DateTimeOffset.UtcNow;
            return null;
        }

        private TimeSpan ComputeDelay(int attempt, TimeSpan? retryAfter)
        {
            TimeSpan delay;
            if (retryAfter is { } ra)
            {
                delay = ra;
            }
            else
            {
                var baseMs = BaseDelay.TotalMilliseconds;
                delay = TimeSpan.FromMilliseconds(baseMs * Math.Pow(2, attempt) + Random.Shared.NextDouble() * baseMs);
            }
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            return delay > MaxDelay ? MaxDelay : delay;
        }
    }
}
