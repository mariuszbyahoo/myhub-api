using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Services.ContentModeration;
using MyHub.VideoHosting.Services.OpenAI;
using MyHub.VideoHosting.Services.Secrets;
using MyHub.VideoHosting.Services.Translation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Unit tests for the moderation seam (OpenAIModerationService) and the extracted translation seam
    /// (OpenAITranslationService), with the OpenAI HttpClient faked. Verifies: allow, block-on-category,
    /// timeout + bounded retry (KAN-204), every provider error incl. 429 → fail-open after retries,
    /// missing-key→fail-open, and translation refusal→block.
    /// </summary>
    public class ModerationSeamTests
    {
        private sealed class StubHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _fn;
            public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) => _fn = fn;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                => Task.FromResult(_fn(request));
        }

        private sealed class FakeTranslation : ITranslationService
        {
            public Func<string, string> Map = s => s; // default: pass-through (already "English")
            public Task<string> TranslateAsync(string text, string targetLanguage, CancellationToken ct = default)
                => Task.FromResult(Map(text));
        }

        /// <summary>Async stub: lets a test hang an attempt until its (per-attempt) token fires.</summary>
        private sealed class AsyncStubHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
            public AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => _fn(request, ct);
        }

        private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> fn) => new(new StubHandler(fn));
        private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static IConfiguration Config(bool withKey = true) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenAI:ApiKey"] = withKey ? "test-key" : null,
                // Fast timeouts/retries so the suite does not sleep; the policy SHAPE is what is under test.
                [OpenAIRetryingSender.TimeoutKey] = "0.2",
                [OpenAIRetryingSender.BaseDelayKey] = "0",
            })
            .Build();

        // The REAL resolver with no secret store — i.e. the env-only precedence branch, which is what
        // these seam tests are about. Stored-beats-env is covered in InstanceSecretStoreTests.
        private static IOpenAIKeyProvider Keys(IConfiguration config) =>
            new OpenAIKeyProvider(config, NullLogger<OpenAIKeyProvider>.Instance);

        private static OpenAIModerationService Moderation(HttpClient http, ITranslationService tr, bool withKey = true,
            ILogger<OpenAIModerationService>? logger = null)
        {
            var config = Config(withKey);
            return new(http, tr, config, Keys(config), logger ?? NullLogger<OpenAIModerationService>.Instance);
        }

        // ── moderation ──────────────────────────────────────────────────────────────
        [Fact]
        public async Task Clean_content_is_allowed()
        {
            var http = Client(_ => Json(HttpStatusCode.OK, "{\"results\":[{\"flagged\":false,\"categories\":{\"hate\":false,\"sexual/minors\":false}}]}"));
            var res = await Moderation(http, new FakeTranslation()).CheckAsync("hello", CancellationToken.None);
            Assert.True(res.IsAllowed);
            Assert.Empty(res.FlaggedCategories);
        }

        [Fact]
        public async Task Blocked_category_blocks()
        {
            var http = Client(_ => Json(HttpStatusCode.OK, "{\"results\":[{\"flagged\":true,\"categories\":{\"hate\":true}}]}"));
            var res = await Moderation(http, new FakeTranslation()).CheckAsync("bad", CancellationToken.None);
            Assert.False(res.IsAllowed);
            Assert.Contains("hate", res.FlaggedCategories);
        }

        [Fact]
        public async Task Tolerated_category_is_allowed()
        {
            // "sexual" is tolerated; only "sexual/minors" blocks.
            var http = Client(_ => Json(HttpStatusCode.OK, "{\"results\":[{\"flagged\":true,\"categories\":{\"sexual\":true,\"sexual/minors\":false}}]}"));
            var res = await Moderation(http, new FakeTranslation()).CheckAsync("adult", CancellationToken.None);
            Assert.True(res.IsAllowed);
        }

        private const string CleanBody = "{\"results\":[{\"flagged\":false,\"categories\":{\"hate\":false}}]}";
        private const string HateBody = "{\"results\":[{\"flagged\":true,\"categories\":{\"hate\":true}}]}";

        // ── KAN-204: timeout + bounded retry; 429 consistent with every other failure ──────
        [Fact]
        public async Task Timeout_is_retried_and_the_retry_succeeds()
        {
            var calls = 0;
            var http = new HttpClient(new AsyncStubHandler(async (_, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    await Task.Delay(Timeout.Infinite, ct); // hangs until the per-attempt timeout fires
                return Json(HttpStatusCode.OK, HateBody);
            }));

            var res = await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);

            Assert.Equal(2, calls);
            Assert.False(res.IsAllowed); // the retried call's verdict is honoured
            Assert.Contains("hate", res.FlaggedCategories);
            Assert.False(res.FailedOpen);
        }

        [Fact]
        public async Task Persistent_timeout_fails_open_after_retries()
        {
            var calls = 0;
            var http = new HttpClient(new AsyncStubHandler(async (_, ct) =>
            {
                Interlocked.Increment(ref calls);
                await Task.Delay(Timeout.Infinite, ct);
                return Json(HttpStatusCode.OK, CleanBody);
            }));

            var res = await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);

            Assert.Equal(3, calls); // 1 + 2 retries
            Assert.True(res.IsAllowed);
            Assert.True(res.FailedOpen);
        }

        [Fact]
        public async Task Three_429s_fail_open_with_a_warning_and_no_rate_limit_block()
        {
            var calls = 0;
            var log = new CapturingLogger();
            var http = Client(_ => { calls++; return Json(HttpStatusCode.TooManyRequests, "{}"); });

            var res = await Moderation(http, new FakeTranslation(), logger: log).CheckAsync("secret comment body", CancellationToken.None);

            Assert.Equal(3, calls);
            Assert.True(res.IsAllowed);
            Assert.True(res.FailedOpen);
            Assert.DoesNotContain("rate_limit", res.FlaggedCategories);
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains("failing open"));
            Assert.DoesNotContain(log.Lines, l => l.Contains("secret comment body"));
        }

        [Fact]
        public async Task A_429_then_success_is_honoured()
        {
            var calls = 0;
            var http = Client(_ => ++calls == 1 ? Json(HttpStatusCode.TooManyRequests, "{}") : Json(HttpStatusCode.OK, HateBody));
            var res = await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);
            Assert.Equal(2, calls);
            Assert.False(res.IsAllowed);
        }

        [Theory]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        public async Task Server_error_is_retried_and_the_retry_succeeds(HttpStatusCode code)
        {
            var calls = 0;
            var http = Client(_ => ++calls == 1 ? Json(code, "boom") : Json(HttpStatusCode.OK, HateBody));
            var res = await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);
            Assert.Equal(2, calls);
            Assert.False(res.IsAllowed);
        }

        [Fact]
        public async Task Server_error_fails_open_after_retries()
        {
            var calls = 0;
            var http = Client(_ => { calls++; return Json(HttpStatusCode.InternalServerError, "boom"); });
            var res = await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);
            Assert.Equal(3, calls);
            Assert.True(res.IsAllowed);
            Assert.True(res.FailedOpen);
        }

        [Fact]
        public async Task Non_transient_4xx_is_not_retried_and_fails_open()
        {
            var calls = 0;
            var http = Client(_ => { calls++; return Json(HttpStatusCode.BadRequest, "{}"); });
            var res = await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);
            Assert.Equal(1, calls);
            Assert.True(res.IsAllowed);
            Assert.True(res.FailedOpen);
        }

        [Fact]
        public async Task Transport_exception_fails_open()
        {
            var calls = 0;
            var http = new HttpClient(new StubHandler(_ => { calls++; throw new HttpRequestException("network down"); }));
            var res = await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);
            Assert.Equal(3, calls);
            Assert.True(res.IsAllowed);
            Assert.True(res.FailedOpen);
        }

        [Fact]
        public async Task Retry_after_header_is_honoured()
        {
            var calls = 0;
            var http = Client(_ =>
            {
                if (++calls > 1) return Json(HttpStatusCode.OK, CleanBody);
                var r = Json(HttpStatusCode.TooManyRequests, "{}");
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(300));
                return r;
            });
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var res = await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);

            // Base delay is 0 in these tests, so any wait at all came from Retry-After.
            Assert.True(sw.ElapsedMilliseconds >= 250, $"waited only {sw.ElapsedMilliseconds} ms");
            Assert.Equal(2, calls);
            Assert.True(res.IsAllowed);
            Assert.False(res.FailedOpen);
        }

        [Fact]
        public async Task Retry_after_is_capped_at_five_seconds()
        {
            var calls = 0;
            var http = Client(_ =>
            {
                if (++calls > 1) return Json(HttpStatusCode.OK, CleanBody);
                var r = Json(HttpStatusCode.TooManyRequests, "{}");
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
                return r;
            });
            var sw = System.Diagnostics.Stopwatch.StartNew();

            await Moderation(http, new FakeTranslation()).CheckAsync("x", CancellationToken.None);

            Assert.Equal(2, calls);
            Assert.InRange(sw.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(9));
        }

        [Fact]
        public async Task Caller_cancellation_is_not_retried()
        {
            var calls = 0;
            using var cts = new CancellationTokenSource();
            var http = new HttpClient(new AsyncStubHandler(async (_, ct) =>
            {
                Interlocked.Increment(ref calls);
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, ct);
                return Json(HttpStatusCode.OK, CleanBody);
            }));
            var sender = new OpenAIRetryingSender(http, Config(), NullLogger.Instance, "Test");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                sender.SendAsync(() => new HttpRequestMessage(HttpMethod.Post, "https://example.invalid"), cts.Token));
            Assert.Equal(1, calls);
        }

        [Fact]
        public void Defaults_match_the_ticket_when_nothing_is_configured()
        {
            var sender = new OpenAIRetryingSender(new HttpClient(), new ConfigurationBuilder().Build(), NullLogger.Instance, "Test");
            Assert.Equal(TimeSpan.FromSeconds(10), sender.Timeout);
            Assert.Equal(2, sender.MaxRetries);
        }

        // ── KAN-211: total budget for the whole translate → moderate pipeline ──────────
        private static IConfiguration BudgetConfig(string budgetSeconds) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenAI:ApiKey"] = "test-key",
                [OpenAIModerationService.CommentBudgetKey] = budgetSeconds,
                // Default per-call timeout (10 s) and retries on purpose: the budget must cut them short.
            })
            .Build();

        private static HttpClient Hanging(Action? onCall = null) => new(new AsyncStubHandler(async (_, ct) =>
        {
            onCall?.Invoke();
            await Task.Delay(Timeout.Infinite, ct);
            return Json(HttpStatusCode.OK, CleanBody);
        }));

        [Fact]
        public void Comment_budget_defaults_to_eight_seconds()
        {
            var config = new ConfigurationBuilder().Build();
            var svc = new OpenAIModerationService(new HttpClient(), new FakeTranslation(), config, Keys(config),
                NullLogger<OpenAIModerationService>.Instance);
            Assert.Equal(TimeSpan.FromSeconds(8), svc.CommentBudget);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("-3")]
        [InlineData("nonsense")]
        public void Invalid_comment_budget_falls_back_to_the_default(string raw)
        {
            var config = BudgetConfig(raw);
            var svc = new OpenAIModerationService(new HttpClient(), new FakeTranslation(), config, Keys(config),
                NullLogger<OpenAIModerationService>.Instance);
            Assert.Equal(OpenAIModerationService.DefaultCommentBudget, svc.CommentBudget);
        }

        [Fact]
        public async Task Hanging_translation_and_moderation_fail_open_within_the_budget_with_a_warning()
        {
            var config = BudgetConfig("0.5");
            var log = new CapturingLogger();
            var calls = 0;
            var translation = new OpenAITranslationService(Hanging(() => Interlocked.Increment(ref calls)), config, Keys(config),
                NullLogger<OpenAITranslationService>.Instance);
            var moderation = new OpenAIModerationService(Hanging(() => Interlocked.Increment(ref calls)), translation, config,
                Keys(config), log);
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var res = await moderation.CheckAsync("secret comment body", CancellationToken.None);

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"took {sw.Elapsed.TotalSeconds:0.00} s");
            Assert.True(res.IsAllowed);
            Assert.True(res.FailedOpen);
            Assert.Equal(1, calls); // translation's first attempt hung; the budget stopped every retry and the moderation call
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains("budget"));
            Assert.DoesNotContain(log.Lines, l => l.Contains("secret comment body"));
        }

        [Fact]
        public async Task Hanging_moderation_after_a_fast_translation_fails_open_within_the_budget()
        {
            var config = BudgetConfig("0.5");
            var log = new CapturingLogger();
            var moderation = new OpenAIModerationService(Hanging(), new FakeTranslation(), config, Keys(config), log);
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var res = await moderation.CheckAsync("x", CancellationToken.None);

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"took {sw.Elapsed.TotalSeconds:0.00} s");
            Assert.True(res.IsAllowed);
            Assert.True(res.FailedOpen);
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Line.Contains("budget"));
        }

        [Fact]
        public async Task A_fast_provider_is_unaffected_by_the_budget()
        {
            var config = BudgetConfig("0.5");
            var moderation = new OpenAIModerationService(Client(_ => Json(HttpStatusCode.OK, HateBody)), new FakeTranslation(),
                config, Keys(config), NullLogger<OpenAIModerationService>.Instance);

            var res = await moderation.CheckAsync("x", CancellationToken.None);

            Assert.False(res.IsAllowed);
            Assert.False(res.FailedOpen);
        }

        [Fact]
        public async Task Status_probe_is_a_single_attempt()
        {
            var calls = 0;
            var http = Client(_ => { calls++; return Json(HttpStatusCode.ServiceUnavailable, "{}"); });
            var status = await Moderation(http, new FakeTranslation()).GetStatusAsync(CancellationToken.None);
            Assert.Equal(1, calls);
            Assert.Equal(ModerationStatus.ReasonUnreachable, status.Reason);
        }

        [Fact]
        public async Task Translation_refusal_behaviour_is_unchanged_and_not_a_fail_open()
        {
            var tr = new FakeTranslation { Map = _ => ITranslationService.RefusedSentinel };
            var res = await Moderation(Client(_ => Json(HttpStatusCode.OK, CleanBody)), tr).CheckAsync("x", CancellationToken.None);
            Assert.False(res.IsAllowed);
            Assert.Equal(new[] { "translation_refused" }, res.FlaggedCategories);
            Assert.False(res.FailedOpen);
        }

        [Fact]
        public async Task Translation_5xx_is_retried_and_the_retry_succeeds()
        {
            var calls = 0;
            var http = Client(_ => ++calls == 1
                ? Json(HttpStatusCode.ServiceUnavailable, "{}")
                : Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"hello world\"}}]}"));
            var res = await Translation(http).TranslateAsync("witaj świecie", "English", CancellationToken.None);
            Assert.Equal(2, calls);
            Assert.Equal("hello world", res);
        }

        [Fact]
        public async Task Missing_api_key_fails_open_without_calling_openai()
        {
            var called = false;
            var http = Client(_ => { called = true; return Json(HttpStatusCode.OK, "{}"); });
            var res = await Moderation(http, new FakeTranslation(), withKey: false).CheckAsync("x", CancellationToken.None);
            Assert.True(res.IsAllowed);
            Assert.False(called);
        }

        [Fact]
        public async Task Translation_refusal_blocks_before_moderation()
        {
            var called = false;
            var http = Client(_ => { called = true; return Json(HttpStatusCode.OK, "{}"); });
            var tr = new FakeTranslation { Map = _ => ITranslationService.RefusedSentinel };
            var res = await Moderation(http, tr).CheckAsync("polish offensive", CancellationToken.None);
            Assert.False(res.IsAllowed);
            Assert.Contains("translation_refused", res.FlaggedCategories);
            Assert.False(called); // moderation endpoint never hit
        }

        [Fact]
        public void BuildUserMessage_is_english_with_one_bullet_per_category()
        {
            var msg = OpenAIModerationService.BuildUserMessage(new[] { "hate", "sexual/minors" });
            Assert.Contains("cannot be posted", msg);
            Assert.Equal(2, msg.Split('•').Length - 1);
        }

        // ── translation seam ─────────────────────────────────────────────────────────
        private static OpenAITranslationService Translation(HttpClient http, bool withKey = true)
        {
            var config = Config(withKey);
            return new(http, config, Keys(config), NullLogger<OpenAITranslationService>.Instance);
        }

        [Fact]
        public async Task Translation_returns_model_output()
        {
            var http = Client(_ => Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"hello world\"}}]}"));
            var res = await Translation(http).TranslateAsync("witaj świecie", "English", CancellationToken.None);
            Assert.Equal("hello world", res);
        }

        [Fact]
        public async Task Translation_refusal_returns_sentinel()
        {
            var http = Client(_ => Json(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"I'm sorry, I can't help with that.\"}}]}"));
            var res = await Translation(http).TranslateAsync("x", "English", CancellationToken.None);
            Assert.Equal(ITranslationService.RefusedSentinel, res);
        }

        [Fact]
        public async Task Translation_http_error_returns_original()
        {
            var http = Client(_ => Json(HttpStatusCode.InternalServerError, "boom"));
            var res = await Translation(http).TranslateAsync("original text", "English", CancellationToken.None);
            Assert.Equal("original text", res);
        }

        [Fact]
        public async Task Translation_missing_key_returns_original()
        {
            var http = Client(_ => Json(HttpStatusCode.OK, "{}"));
            var res = await Translation(http, withKey: false).TranslateAsync("original text", "English", CancellationToken.None);
            Assert.Equal("original text", res);
        }

        // ── status probe (drives the admin badge) ───────────────────────────────────
        // The seam fails open, so "not moderating" is otherwise invisible. These pin the three ways it
        // can be silently off, and make sure a healthy probe is the ONLY thing that reports active.

        [Fact]
        public async Task Status_without_a_key_is_inactive_no_key_and_never_calls_the_provider()
        {
            var called = false;
            var http = Client(_ => { called = true; return Json(HttpStatusCode.OK, "{}"); });

            var status = await Moderation(http, new FakeTranslation(), withKey: false).GetStatusAsync(CancellationToken.None);

            Assert.Equal(ModerationStatus.Inactive, status.Status);
            Assert.Equal(ModerationStatus.ReasonNoKey, status.Reason);
            Assert.False(called); // no key -> decided locally, no outbound request
            Assert.False(string.IsNullOrWhiteSpace(status.Model));
        }

        [Fact]
        public async Task Status_with_a_working_key_is_active_with_no_reason()
        {
            var http = Client(_ => Json(HttpStatusCode.OK, "{\"results\":[{\"categories\":{}}]}"));

            var status = await Moderation(http, new FakeTranslation()).GetStatusAsync(CancellationToken.None);

            Assert.Equal(ModerationStatus.Active, status.Status);
            Assert.Null(status.Reason);
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task Status_with_a_rejected_key_is_inactive_key_rejected(HttpStatusCode code)
        {
            var http = Client(_ => Json(code, "{\"error\":{}}"));

            var status = await Moderation(http, new FakeTranslation()).GetStatusAsync(CancellationToken.None);

            Assert.Equal(ModerationStatus.Inactive, status.Status);
            Assert.Equal(ModerationStatus.ReasonKeyRejected, status.Reason);
        }

        [Fact]
        public async Task Status_on_a_server_error_is_inactive_unreachable()
        {
            var http = Client(_ => Json(HttpStatusCode.InternalServerError, "{}"));

            var status = await Moderation(http, new FakeTranslation()).GetStatusAsync(CancellationToken.None);

            Assert.Equal(ModerationStatus.Inactive, status.Status);
            Assert.Equal(ModerationStatus.ReasonUnreachable, status.Reason);
        }

        [Fact]
        public async Task Status_when_the_provider_throws_is_inactive_unreachable_not_an_exception()
        {
            var http = Client(_ => throw new HttpRequestException("network down"));

            var status = await Moderation(http, new FakeTranslation()).GetStatusAsync(CancellationToken.None);

            Assert.Equal(ModerationStatus.Inactive, status.Status);
            Assert.Equal(ModerationStatus.ReasonUnreachable, status.Reason);
        }

        // ── configured flag (the red/green the admin badge binds to) ────────────────
        // Narrower than Status: it answers "is a key wired?", not "is the provider up?".

        [Fact]
        public async Task Without_a_key_the_status_reports_not_configured()
        {
            var http = Client(_ => Json(HttpStatusCode.OK, "{}"));

            var status = await Moderation(http, new FakeTranslation(), withKey: false).GetStatusAsync(CancellationToken.None);

            Assert.False(status.Configured);
            Assert.Equal(ModerationStatus.ReasonNoKey, status.Reason); // machine-readable reason for the badge
        }

        [Fact]
        public async Task With_a_working_key_the_status_reports_configured_and_no_reason()
        {
            var http = Client(_ => Json(HttpStatusCode.OK, "{\"results\":[{\"categories\":{}}]}"));

            var status = await Moderation(http, new FakeTranslation()).GetStatusAsync(CancellationToken.None);

            Assert.True(status.Configured);
            Assert.Null(status.Reason);
        }

        [Fact]
        public async Task A_configured_key_stays_configured_while_the_provider_is_unreachable()
        {
            // An outage is not a misconfiguration. If this flipped to false the badge would go red and
            // send the admin hunting for a key that is already wired.
            var http = Client(_ => throw new HttpRequestException("network down"));

            var status = await Moderation(http, new FakeTranslation()).GetStatusAsync(CancellationToken.None);

            Assert.True(status.Configured);
            Assert.Equal(ModerationStatus.Inactive, status.Status); // still not moderating, and says so
        }

        [Fact]
        public async Task Missing_key_is_the_only_thing_that_reports_not_configured()
        {
            // A key the provider rejects IS configured — "configured" is a statement about configuration,
            // and `reason` is what tells the UI the wired key is bad.
            var http = Client(_ => Json(HttpStatusCode.Unauthorized, "{\"error\":{}}"));

            var status = await Moderation(http, new FakeTranslation()).GetStatusAsync(CancellationToken.None);

            Assert.True(status.Configured);
            Assert.Equal(ModerationStatus.ReasonKeyRejected, status.Reason);
        }

        // ── the key never reaches the logs ───────────────────────────────────────────
        // The acceptance criterion is "no endpoint, LOG LINE, or exception path can emit the key".
        // Endpoints are pinned in AdminModerationStatusEndpointTests; these pin the log side, which is
        // the easy one to break — a `LogWarning("key {Key} rejected", apiKey)` added while debugging a
        // 401 would ship the client's OpenAI credential to the log aggregator forever.
        //
        // Scope, stated honestly: these drive every failure path the seam actually has (401, 500, 429,
        // transport down) and assert the key appears in none of the emitted lines, INCLUDING the
        // exception text that `LogWarning(ex, ...)` renders. What they cannot prove is that no exception
        // could ever carry the Authorization header: HttpClient does not put request headers into
        // exception messages, and this pipeline adds no custom DelegatingHandler that might, but that is
        // a property of the framework rather than something asserted here.

        private const string Secret = "sk-super-secret-client-key";

        private static IConfiguration SecretConfig() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenAI:ApiKey"] = Secret,
                [OpenAIRetryingSender.BaseDelayKey] = "0", // retried paths log too; keep them fast
            })
            .Build();

        // A leaked PREFIX is as bad as the whole key here — an 8-char "which key is this?" debugging aid
        // is exactly the kind of thing this is meant to catch, so assert on the prefix, not the value.
        private static void AssertNoKeyMaterial(CapturingLogger log)
        {
            Assert.NotEmpty(log.Lines); // the failure WAS logged — otherwise this passes vacuously
            Assert.DoesNotContain(log.Lines, line => line.Contains(Secret.Substring(0, 8)));
        }

        public static IEnumerable<object[]> ModerationFailureModes() => new[]
        {
            new object[] { HttpStatusCode.Unauthorized },       // the provider rejected the key
            new object[] { HttpStatusCode.Forbidden },          // ditto
            new object[] { HttpStatusCode.InternalServerError },// provider broken
            new object[] { HttpStatusCode.TooManyRequests },    // rate limited
        };

        [Theory]
        [MemberData(nameof(ModerationFailureModes))]
        public async Task No_moderation_failure_path_writes_the_api_key_to_the_log(HttpStatusCode code)
        {
            var config = SecretConfig();
            var log = new CapturingLogger();
            var moderation = new OpenAIModerationService(
                Client(_ => Json(code, "{\"error\":{}}")), new FakeTranslation(), config, Keys(config), log);

            await moderation.CheckAsync("some comment", CancellationToken.None);
            await moderation.GetStatusAsync(CancellationToken.None);
            await moderation.ProbeKeyAsync(Secret, CancellationToken.None);

            AssertNoKeyMaterial(log);
        }

        [Fact]
        public async Task A_transport_failure_does_not_write_the_api_key_to_the_log()
        {
            // The one path that logs the raw exception object, so the one where key material would most
            // plausibly ride along into the log.
            var config = SecretConfig();
            var log = new CapturingLogger();
            var moderation = new OpenAIModerationService(
                new HttpClient(new StubHandler(_ => throw new HttpRequestException("network down"))),
                new FakeTranslation(), config, Keys(config), log);

            await moderation.CheckAsync("some comment", CancellationToken.None);
            await moderation.ProbeKeyAsync(Secret, CancellationToken.None);

            AssertNoKeyMaterial(log);
        }

        [Fact]
        public async Task Translation_does_not_write_the_api_key_to_the_log_either()
        {
            var config = SecretConfig();
            var log = new CapturingLogger();
            var http = new HttpClient(new StubHandler(_ => throw new HttpRequestException("network down")));

            await new OpenAITranslationService(http, config, Keys(config), log)
                .TranslateAsync("witaj świecie", "English", CancellationToken.None);

            AssertNoKeyMaterial(log);
        }

        /// <summary>Captures the fully formatted message AND the exception text of every log entry.</summary>
        private sealed class CapturingLogger : ILogger<OpenAIModerationService>, ILogger<OpenAITranslationService>
        {
            public readonly List<(LogLevel Level, string Line)> Entries = new();
            public List<string> Lines => Entries.Select(e => e.Line).ToList();

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => Entries.Add((logLevel, formatter(state, exception) + " | " + (exception?.ToString() ?? string.Empty)));
        }
    }
}
