using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Comments;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.Services.ContentModeration;
using MyHub.VideoHosting.Services.Secrets;
using MyHub.VideoHosting.Services.Translation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Unit tests for CommentsController: add/list/delete flow, the IContentAccessResolver gate, and the
    /// moderation block path. Hand-rolled fakes (the project has no mocking library).
    /// </summary>
    public class CommentsControllerTests
    {
        // ── fakes ──────────────────────────────────────────────────────────────────
        private sealed class FakeCommentService : ICommentService
        {
            public List<CommentDto> ToReturn = new();
            public bool DeleteResult = true;
            public (Guid commentId, string userId, bool isAdmin)? LastDelete;
            public (string userId, Guid videoId, string content)? LastAdd;
            public Guid LastCreatedId = Guid.NewGuid();

            public (Guid videoId, string? requestingUserId)? LastGet;

            public Task<List<CommentDto>> GetByVideoAsync(Guid videoId, string? requestingUserId, CancellationToken ct)
            {
                LastGet = (videoId, requestingUserId);
                return Task.FromResult(ToReturn);
            }
            public Task<CommentDto> AddAsync(string userId, Guid videoId, string content, CancellationToken ct)
            {
                LastAdd = (userId, videoId, content);
                return Task.FromResult(new CommentDto(LastCreatedId, "tester", videoId, content, DateTimeOffset.UtcNow, true));
            }
            public Task<bool> DeleteAsync(Guid commentId, string requestingUserId, bool isAdmin, CancellationToken ct)
            {
                LastDelete = (commentId, requestingUserId, isAdmin);
                return Task.FromResult(DeleteResult);
            }

            public ReportOutcome ReportResult = ReportOutcome.Created;
            public (Guid commentId, string reporter, string? reason)? LastReport;
            public List<ReportedCommentDto> Reported = new();
            public bool DismissResult = true;
            public (Guid commentId, string adminId)? LastDismiss;

            public Task<ReportOutcome> ReportAsync(Guid commentId, string reporterUserId, string? reason, CancellationToken ct)
            {
                LastReport = (commentId, reporterUserId, reason);
                return Task.FromResult(ReportResult);
            }
            public Task<List<ReportedCommentDto>> GetReportedAsync(CancellationToken ct) => Task.FromResult(Reported);
            public Task<bool> DismissReportsAsync(Guid commentId, string adminUserId, CancellationToken ct)
            {
                LastDismiss = (commentId, adminUserId);
                return Task.FromResult(DismissResult);
            }
        }

        /// <summary>Settings stub — the global half of the comments switch.</summary>
        private sealed class FakeSettings : ISettingsService
        {
            public MyHubSettingsModel Model = new();
            public MyHubSettingsModel Get() => Model;
            public Task Update(MyHubSettingsModel model) { Model = model; return Task.CompletedTask; }
        }

        private sealed class FakeFilms : IFilmsRepository
        {
            public VideoMetadataDto? Meta;
            public Task<VideoMetadataDto> GetVideoMetadata(Guid videoId) => Task.FromResult(Meta!);
            public Task<VideoMetadataDto> GetVideoMetadata(Guid videoId, string? viewerUserId) => Task.FromResult(Meta!);
            public bool SetCommentsResult = true;
            public (Guid videoId, bool enabled)? LastSetComments;
            public Task<bool> SetCommentsEnabled(Guid videoId, bool enabled)
            {
                LastSetComments = (videoId, enabled);
                return Task.FromResult(SetCommentsResult);
            }
            // unused members:
            public Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null) => throw new NotImplementedException();
            public Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string s, int p, int z, bool marketingOnly = false, MyHub.VideoHosting.Contracts.Enums.CatalogSort sort = default, string? viewerUserId = null) => throw new NotImplementedException();
            public Task<VideoMetadataDto> SaveVideoMetadata(VideoMetadataDto m) => throw new NotImplementedException();
            public Task<VideoMetadataDto> EditVideoMetadata(VideoMetadataDto m) => throw new NotImplementedException();
            public Task<bool> SetAccessFlags(Guid id, bool pub, bool sub, bool? freeForRegistered = null) => throw new NotImplementedException();
            public Task DeleteVideoMetadata(Guid id) => throw new NotImplementedException();
        }

        private sealed class FakeAccess : IContentAccessResolver
        {
            public bool Allow = true;
            public Task<bool> CanAccessVideoAsync(string userId, Guid videoId, bool isPublic, bool includedInSubscription = true, bool freeForRegistered = false)
                => Task.FromResult(Allow);
        }

        private sealed class FakeModeration : IContentModerationService
        {
            public ModerationResult Result = new(true, Array.Empty<string>());
            public Task<ModerationResult> CheckAsync(string content, CancellationToken ct = default) => Task.FromResult(Result);
            public Task<ModerationStatus> GetStatusAsync(CancellationToken ct = default)
                => Task.FromResult(new ModerationStatus(ModerationStatus.Active, null, "test-model"));
            // Admin key-management surface — irrelevant to commenting, present only to satisfy the seam.
            public Task<ModerationStatus> ProbeKeyAsync(string apiKey, CancellationToken ct = default)
                => Task.FromResult(new ModerationStatus(ModerationStatus.Active, null, "test-model"));
            public void InvalidateStatusCache() { }
        }

        private static VideoMetadataDto Film(bool isPublic = false)
        {
            var dto = new VideoMetadataDto(Guid.NewGuid(), "n", "d", "1:00", "t.jpg", "blob", DateTimeOffset.UtcNow);
            dto.IsPublic = isPublic;
            dto.IncludedInSubscription = true;
            return dto;
        }

        /// <summary>
        /// Stands in for the JwtBearer handler that the public GET resolves explicitly. Returns NoResult
        /// (i.e. anonymous) unless a principal is supplied.
        /// </summary>
        private sealed class FakeAuth : Microsoft.AspNetCore.Authentication.IAuthenticationService
        {
            public ClaimsPrincipal? JwtPrincipal;

            public Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
                => Task.FromResult(JwtPrincipal is null
                    ? Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult()
                    : Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
                        new Microsoft.AspNetCore.Authentication.AuthenticationTicket(JwtPrincipal, scheme ?? "Bearer")));

            public Task ChallengeAsync(HttpContext c, string? s, Microsoft.AspNetCore.Authentication.AuthenticationProperties? p) => Task.CompletedTask;
            public Task ForbidAsync(HttpContext c, string? s, Microsoft.AspNetCore.Authentication.AuthenticationProperties? p) => Task.CompletedTask;
            public Task SignInAsync(HttpContext c, string? s, ClaimsPrincipal u, Microsoft.AspNetCore.Authentication.AuthenticationProperties? p) => Task.CompletedTask;
            public Task SignOutAsync(HttpContext c, string? s, Microsoft.AspNetCore.Authentication.AuthenticationProperties? p) => Task.CompletedTask;
        }

        private static ClaimsPrincipal Principal(string userId, bool admin)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId) };
            if (admin) claims.Add(new Claim(ClaimTypes.Role, "admin"));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        }

        private static CommentsController Build(FakeCommentService svc, FakeFilms films, FakeAccess access,
            IContentModerationService mod, string userId = "user-1", bool admin = false, string? jwtUserId = null,
            FakeSettings? settings = null, ILogger<CommentsController>? logger = null)
        {
            var controller = new CommentsController(svc, films, access, mod,
                settings ?? new FakeSettings(), logger ?? NullLogger<CommentsController>.Instance);
            var user = Principal(userId, admin);

            // The public GET resolves the JwtBearer scheme itself, so the test HttpContext needs an
            // IAuthenticationService in RequestServices. jwtUserId == null models an anonymous reader.
            var services = new ServiceCollection();
            services.AddSingleton<Microsoft.AspNetCore.Authentication.IAuthenticationService>(
                new FakeAuth { JwtPrincipal = jwtUserId is null ? null : Principal(jwtUserId, admin) });

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user, RequestServices = services.BuildServiceProvider() }
            };
            return controller;
        }

        // ── tests ──────────────────────────────────────────────────────────────────
        [Fact]
        public async Task Get_returns_the_service_list()
        {
            var svc = new FakeCommentService { ToReturn = new() { new CommentDto(Guid.NewGuid(), "n", Guid.NewGuid(), "hi", DateTimeOffset.UtcNow, false) } };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration());
            var res = await c.GetByVideo(Guid.NewGuid(), CancellationToken.None);
            var ok = Assert.IsType<OkObjectResult>(res);
            Assert.Single((List<CommentDto>)ok.Value!);
        }

        [Fact]
        public async Task Get_anonymous_reader_succeeds_and_passes_no_user()
        {
            var svc = new FakeCommentService { ToReturn = new() { new CommentDto(Guid.NewGuid(), "n", Guid.NewGuid(), "hi", DateTimeOffset.UtcNow, false) } };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration(), jwtUserId: null);
            var vid = Guid.NewGuid();

            var res = await c.GetByVideo(vid, CancellationToken.None);

            Assert.IsType<OkObjectResult>(res);
            Assert.Equal((vid, (string?)null), svc.LastGet); // anonymous → IsMine can only be false
        }

        [Fact]
        public async Task Get_authenticated_reader_passes_lowercased_userId_for_isMine()
        {
            var svc = new FakeCommentService();
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration(), jwtUserId: "USER-ABC");
            var vid = Guid.NewGuid();

            await c.GetByVideo(vid, CancellationToken.None);

            Assert.Equal((vid, (string?)"user-abc"), svc.LastGet);
        }

        [Theory]
        [InlineData("Mariusz K", "mariusz@myhub.com.pl", "Mariusz K")]  // DisplayName wins
        [InlineData("  Spaced  ", "a@b.com", "Spaced")]                 // trimmed
        [InlineData(null, "mariusz@myhub.com.pl", "mariusz")]           // falls back to local part
        [InlineData("", "mariusz@myhub.com.pl", "mariusz")]             // blank == unset
        [InlineData("   ", "mariusz@myhub.com.pl", "mariusz")]
        [InlineData(null, null, "User")]
        public void ResolveAuthor_prefers_DisplayName_and_never_yields_an_address(string? display, string? userName, string expected)
        {
            var author = CommentDto.ResolveAuthor(display, userName);
            Assert.Equal(expected, author);
            Assert.DoesNotContain("@", author);
        }

        [Theory]
        [InlineData("ok name", null)]
        [InlineData("a", "at least")]
        [InlineData("me@example.com", "cannot contain '@'")]
        public void DisplayName_validation_rejects_addresses_and_too_short(string name, string? expectedFragment)
        {
            var error = ProfileController.Validate(name);
            if (expectedFragment == null) Assert.Null(error);
            else Assert.Contains(expectedFragment, error);
        }

        [Fact]
        public void DisplayName_validation_rejects_over_length()
        {
            Assert.Contains("at most", ProfileController.Validate(new string('x', ProfileController.MaxLength + 1)));
        }

        [Theory]
        [InlineData("mariusz@myhub.com.pl", "mariusz")]
        [InlineData("someone@example.com", "someone")]
        [InlineData("plainname", "plainname")]
        [InlineData("", "User")]
        [InlineData(null, "User")]
        [InlineData("@nolocalpart.com", "User")]
        public void ToDisplayLabel_never_returns_an_address(string? stored, string expected)
        {
            var label = CommentDto.ToDisplayLabel(stored);
            Assert.Equal(expected, label);
            Assert.DoesNotContain("@", label);
        }

        [Fact]
        public async Task Post_missing_video_returns_404()
        {
            var c = Build(new FakeCommentService(), new FakeFilms { Meta = null }, new FakeAccess(), new FakeModeration());
            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "hi" }, CancellationToken.None);
            Assert.IsType<NotFoundObjectResult>(res);
        }

        [Fact]
        public async Task Post_no_access_returns_forbid_and_does_not_write()
        {
            var svc = new FakeCommentService();
            var c = Build(svc, new FakeFilms { Meta = Film() }, new FakeAccess { Allow = false }, new FakeModeration());
            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "hi" }, CancellationToken.None);
            Assert.IsType<ForbidResult>(res);
            Assert.Null(svc.LastAdd);
        }

        [Fact]
        public async Task Post_moderation_block_returns_422_and_does_not_write()
        {
            var svc = new FakeCommentService();
            var mod = new FakeModeration { Result = new ModerationResult(false, new[] { "hate" }) };
            var c = Build(svc, new FakeFilms { Meta = Film() }, new FakeAccess { Allow = true }, mod);
            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "bad" }, CancellationToken.None);
            Assert.IsType<UnprocessableEntityObjectResult>(res);
            Assert.Null(svc.LastAdd);
        }

        [Fact]
        public async Task Post_allowed_writes_and_returns_201_with_lowercased_userId()
        {
            var svc = new FakeCommentService();
            var c = Build(svc, new FakeFilms { Meta = Film(isPublic: true) }, new FakeAccess { Allow = true }, new FakeModeration(), userId: "USER-XYZ");
            var vid = Guid.NewGuid();
            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = vid, Content = "nice" }, CancellationToken.None);
            Assert.IsType<CreatedAtActionResult>(res);
            Assert.Equal(("user-xyz", vid, "nice"), svc.LastAdd);
        }

        // KAN-204: a fail-open (provider unavailable after retries) still publishes, and leaves a Warning
        // carrying the comment id — never the text — so unmoderated comments can be found later.
        [Fact]
        public async Task Post_fail_open_publishes_and_logs_a_warning_with_the_comment_id_not_the_text()
        {
            var svc = new FakeCommentService();
            var log = new CapturingControllerLogger();
            var mod = new FakeModeration { Result = new ModerationResult(true, Array.Empty<string>(), FailedOpen: true) };
            var c = Build(svc, new FakeFilms { Meta = Film(isPublic: true) }, new FakeAccess { Allow = true }, mod, logger: log);

            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "secret comment body" }, CancellationToken.None);

            Assert.IsType<CreatedAtActionResult>(res);
            var warning = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
            Assert.Contains(svc.LastCreatedId.ToString(), warning.Message);
            Assert.DoesNotContain(log.Entries, e => e.Message.Contains("secret comment body"));
        }

        [Fact]
        public async Task Post_moderated_allow_logs_no_fail_open_warning()
        {
            var log = new CapturingControllerLogger();
            var c = Build(new FakeCommentService(), new FakeFilms { Meta = Film(isPublic: true) }, new FakeAccess { Allow = true },
                new FakeModeration(), logger: log);

            await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "hi" }, CancellationToken.None);

            Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Warning);
        }

        // KAN-211: OpenAI HANGS (accepts the connection, never answers). Without a total budget the POST
        // would sit through translate (3 × 10 s) + moderate (3 × 10 s). With the budget it must return
        // within budget + 1 s, publish the comment (fail-open), and log the fail-open Warning.
        // Real translation + moderation services, default per-call timeout/retries — only the transport is fake.
        [Fact]
        public async Task Post_with_a_hanging_provider_returns_within_the_budget_and_publishes_fail_open()
        {
            const double budgetSeconds = 1;
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenAI:ApiKey"] = "test-key",
                    [OpenAIModerationService.CommentBudgetKey] = budgetSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
                .Build();
            var calls = 0;
            HttpClient Hanging() => new(new HangingHandler(() => Interlocked.Increment(ref calls)));
            var keys = new OpenAIKeyProvider(config, NullLogger<OpenAIKeyProvider>.Instance);
            var translation = new OpenAITranslationService(Hanging(), config, keys, NullLogger<OpenAITranslationService>.Instance);
            var moderation = new OpenAIModerationService(Hanging(), translation, config, keys, NullLogger<OpenAIModerationService>.Instance);

            var svc = new FakeCommentService();
            var log = new CapturingControllerLogger();
            var c = Build(svc, new FakeFilms { Meta = Film(isPublic: true) }, new FakeAccess { Allow = true }, moderation, logger: log);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "secret comment body" }, CancellationToken.None);
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(budgetSeconds + 1), $"POST took {sw.Elapsed.TotalSeconds:0.00} s");
            Assert.True(calls >= 1); // the provider was actually reached (and hung)
            Assert.IsType<CreatedAtActionResult>(res);
            Assert.NotNull(svc.LastAdd); // published
            var warning = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
            Assert.Contains("fail-open", warning.Message);
            Assert.Contains(svc.LastCreatedId.ToString(), warning.Message);
            Assert.DoesNotContain(log.Entries, e => e.Message.Contains("secret comment body"));
        }

        /// <summary>Accepts the request and never answers — returns only when the token is cancelled.</summary>
        private sealed class HangingHandler : HttpMessageHandler
        {
            private readonly Action _onCall;
            public HangingHandler(Action onCall) => _onCall = onCall;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                _onCall();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("unreachable");
            }
        }

        private sealed class CapturingControllerLogger : ILogger<CommentsController>
        {
            public readonly List<(LogLevel Level, string Message)> Entries = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
        }

        [Fact]
        public async Task Post_blank_content_returns_400()
        {
            var c = Build(new FakeCommentService(), new FakeFilms { Meta = Film() }, new FakeAccess(), new FakeModeration());
            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "   " }, CancellationToken.None);
            Assert.IsType<BadRequestObjectResult>(res);
        }

        [Fact]
        public async Task Delete_passes_isAdmin_and_returns_204_on_success()
        {
            var svc = new FakeCommentService { DeleteResult = true };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration(), userId: "OWNER", admin: true);
            var id = Guid.NewGuid();
            var res = await c.Delete(id, CancellationToken.None);
            Assert.IsType<NoContentResult>(res);
            Assert.Equal((id, "owner", true), svc.LastDelete);
        }

        [Fact]
        public async Task Delete_not_permitted_returns_forbid()
        {
            var svc = new FakeCommentService { DeleteResult = false };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration(), userId: "someone", admin: false);
            var res = await c.Delete(Guid.NewGuid(), CancellationToken.None);
            Assert.IsType<ForbidResult>(res);
        }

        // ── comments on/off switch ────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Post_is_rejected_with_409_when_the_GLOBAL_switch_is_off()
        {
            var svc = new FakeCommentService();
            var settings = new FakeSettings { Model = new MyHubSettingsModel { CommentsEnabled = false } };
            var c = Build(svc, new FakeFilms { Meta = Film(isPublic: true) }, new FakeAccess { Allow = true },
                new FakeModeration(), settings: settings);

            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "hi" }, CancellationToken.None);

            Assert.IsType<ConflictObjectResult>(res);
            Assert.Null(svc.LastAdd); // never persisted
        }

        [Fact]
        public async Task Post_is_rejected_with_409_when_the_PER_VIDEO_switch_is_off()
        {
            var svc = new FakeCommentService();
            var film = Film(isPublic: true);
            film.CommentsEnabled = false;
            var c = Build(svc, new FakeFilms { Meta = film }, new FakeAccess { Allow = true }, new FakeModeration());

            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "hi" }, CancellationToken.None);

            Assert.IsType<ConflictObjectResult>(res);
            Assert.Null(svc.LastAdd);
        }

        [Fact]
        public async Task Post_succeeds_when_BOTH_switches_are_on()
        {
            var svc = new FakeCommentService();
            var c = Build(svc, new FakeFilms { Meta = Film(isPublic: true) }, new FakeAccess { Allow = true }, new FakeModeration());

            var res = await c.Add(new CommentsController.AddCommentRequest { VideoId = Guid.NewGuid(), Content = "hi" }, CancellationToken.None);

            Assert.IsType<CreatedAtActionResult>(res);
            Assert.NotNull(svc.LastAdd);
        }

        [Fact]
        public void Public_settings_read_exposes_only_the_boolean()
        {
            var settings = new FakeSettings { Model = new MyHubSettingsModel { CommentsEnabled = false, CalendlyEnabled = true } };
            var c = Build(new FakeCommentService(), new FakeFilms(), new FakeAccess(), new FakeModeration(), settings: settings);

            var ok = Assert.IsType<OkObjectResult>(c.GetCommentsSettings());
            var payload = Assert.IsType<CommentsController.CommentsSettingsResponse>(ok.Value);
            Assert.False(payload.CommentsEnabled);
            // The response type has exactly one property — no other setting can ride along.
            Assert.Single(typeof(CommentsController.CommentsSettingsResponse).GetProperties());
        }

        [Fact]
        public async Task Admin_global_toggle_preserves_unrelated_settings()
        {
            var settings = new FakeSettings { Model = new MyHubSettingsModel { CommentsEnabled = true, CalendlyEnabled = true, AboutSeededV1 = true } };
            var c = Build(new FakeCommentService(), new FakeFilms(), new FakeAccess(), new FakeModeration(), settings: settings);

            await c.SetCommentsSettings(new CommentsController.SetCommentsEnabledRequest { Enabled = false });

            Assert.False(settings.Model.CommentsEnabled);
            Assert.True(settings.Model.CalendlyEnabled);  // read-modify-write, not a blind overwrite
            Assert.True(settings.Model.AboutSeededV1);
        }

        [Fact]
        public async Task Admin_per_video_toggle_writes_through_and_404s_on_a_missing_video()
        {
            var films = new FakeFilms();
            var c = Build(new FakeCommentService(), films, new FakeAccess(), new FakeModeration());
            var vid = Guid.NewGuid();

            await c.SetVideoCommentsEnabled(vid, new CommentsController.SetCommentsEnabledRequest { Enabled = false });
            Assert.Equal((vid, false), films.LastSetComments);

            films.SetCommentsResult = false;
            var missing = await c.SetVideoCommentsEnabled(Guid.NewGuid(), new CommentsController.SetCommentsEnabledRequest { Enabled = true });
            Assert.IsType<NotFoundObjectResult>(missing);
        }

        // ── reporting ─────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Report_creates_and_passes_the_lowercased_reporter()
        {
            var svc = new FakeCommentService { ReportResult = ReportOutcome.Created };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration(), userId: "USER-R");
            var id = Guid.NewGuid();

            var res = await c.Report(id, new CommentsController.ReportCommentRequest { Reason = "spam" }, CancellationToken.None);

            Assert.Equal(201, Assert.IsType<ObjectResult>(res).StatusCode);
            Assert.Equal((id, "user-r", (string?)"spam"), svc.LastReport);
        }

        [Fact]
        public async Task Report_twice_is_idempotent_not_an_error()
        {
            var svc = new FakeCommentService { ReportResult = ReportOutcome.AlreadyReported };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration());

            var res = await c.Report(Guid.NewGuid(), null, CancellationToken.None);

            Assert.IsType<OkObjectResult>(res); // 200, not a 409/500
        }

        [Fact]
        public async Task Report_on_a_missing_comment_returns_404()
        {
            var svc = new FakeCommentService { ReportResult = ReportOutcome.CommentNotFound };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration());

            Assert.IsType<NotFoundObjectResult>(await c.Report(Guid.NewGuid(), null, CancellationToken.None));
        }

        [Fact]
        public async Task Report_reason_is_length_capped()
        {
            var svc = new FakeCommentService();
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration());

            await c.Report(Guid.NewGuid(), new CommentsController.ReportCommentRequest { Reason = new string('x', 5000) }, CancellationToken.None);

            Assert.Equal(500, svc.LastReport!.Value.reason!.Length);
        }

        [Fact]
        public async Task Dismiss_passes_the_admin_id_and_404s_when_nothing_is_open()
        {
            var svc = new FakeCommentService { DismissResult = true };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration(), userId: "ADMIN-1", admin: true);
            var id = Guid.NewGuid();

            Assert.IsType<NoContentResult>(await c.DismissReports(id, CancellationToken.None));
            Assert.Equal((id, "admin-1"), svc.LastDismiss);

            svc.DismissResult = false;
            Assert.IsType<NotFoundObjectResult>(await c.DismissReports(Guid.NewGuid(), CancellationToken.None));
        }

        [Fact]
        public async Task Admin_reports_queue_is_returned_as_is()
        {
            var svc = new FakeCommentService
            {
                Reported = new() { new ReportedCommentDto(Guid.NewGuid(), Guid.NewGuid(), "someone", "text", DateTimeOffset.UtcNow, 3, "spam", DateTimeOffset.UtcNow) }
            };
            var c = Build(svc, new FakeFilms(), new FakeAccess(), new FakeModeration(), admin: true);

            var ok = Assert.IsType<OkObjectResult>(await c.GetReports(CancellationToken.None));
            var list = Assert.IsType<List<ReportedCommentDto>>(ok.Value);
            Assert.Equal(3, list[0].ReportCount);
            Assert.DoesNotContain("@", list[0].Author); // the admin queue is de-PII'd too
        }
    }
}
