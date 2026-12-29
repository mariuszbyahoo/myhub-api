using MyHub.VideoHosting.Tests.Creator;
using MyHub.VideoHosting.Contracts.Repositories;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.BackgroundJobs;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.Repositories;
using MyHub.VideoHosting.Services.Processing;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.States;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MyHub.VideoHosting.Tests.Processing
{
    // KAN-205: ProcessingController had no HTTP-level tests. This pins the upload authorization matrix
    // (admin / creator / subscriber / anonymous) on every route, the scheme each route is pinned to
    // (Identity cookie for the legacy multipart /upload, /thumbnail and status; JwtBearer for presign +
    // complete), and the deprecated legacy /upload path end to end. Self-hosts the real controller with
    // fakes (same shape as StripeAccountsControllerAuthTests), so no Postgres/R2/ffmpeg is touched; the
    // REAL UploadValidator is used so admission is the shipped rule set.
    public class ProcessingControllerTests
    {
        public enum As { Anonymous, Subscriber, Creator, Admin }

        private static readonly Lazy<InMemoryStorage> LegacyHangfireStorage = new(() =>
        {
            var storage = new InMemoryStorage();
            JobStorage.Current = storage;
            return storage;
        });

        private const string Cookie = AuthSchemes.IdentityApplication;
        internal const string CallerId = "aaaaaaaa-0000-0000-0000-00000000000a";
        private const string Bearer = JwtBearerDefaults.AuthenticationScheme;

        private sealed class Hosted : IDisposable
        {
            public TestServer Server = null!;
            public HttpClient Client = null!;
            public FakeProcessingRepository Repo = null!;
            public FakeStorage Storage = null!;
            public RecordingJobClient Jobs = null!;
            public FakeCreatorRepository Creators = null!;
            public void Dispose() { Client.Dispose(); Server.Dispose(); }
        }

        // `credentialScheme` is the scheme the caller's credential belongs to (a stac bearer token vs the
        // Identity application cookie). The test handler only authenticates under that scheme, so a route
        // pinned to the OTHER scheme sees an anonymous caller — exactly like production.
        private static Hosted Host(As identity, string credentialScheme, long usedStorageBytes = 0)
        {
            var h = new Hosted
            {
                Repo = new FakeProcessingRepository { UsedBytes = usedStorageBytes },
                Storage = new FakeStorage(),
                Jobs = new RecordingJobClient(),
                Creators = new FakeCreatorRepository(),
            };
            // The caller exists in AspNetUsers (uploader ids are resolved against the store) and, when acting as
            // a creator, holds the role there too.
            h.Creators.Users.Add(CallerId);
            if (identity == As.Creator) h.Creators.Creators.Add(CallerId);
            var dbName = Guid.NewGuid().ToString();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(ProcessingController).Assembly);
                    services.AddSingleton<IProcessingRepository>(h.Repo);
                    services.AddSingleton<IVideoStorageProviderResolver>(new FakeStorageResolver(h.Storage));
                    services.AddSingleton<IThumbnailGenerator, NoopThumbnails>();
                    services.AddSingleton<IBackgroundJobClient>(h.Jobs);
                    services.AddSingleton(new UploadValidationOptions());
                    services.AddScoped<IUploadValidator, UploadValidator>();
                    services.AddSingleton<ICreatorRepository>(h.Creators);
                    services.AddFilmManagementAuthorization();
                    services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization();
                    services.AddAuthentication(Bearer)
                        .AddScheme<TestAuthOptions, TestAuthHandler>(Bearer, o => { o.Identity = identity; o.CredentialScheme = credentialScheme; })
                        .AddScheme<TestAuthOptions, TestAuthHandler>(Cookie, o => { o.Identity = identity; o.CredentialScheme = credentialScheme; });
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            h.Server = new TestServer(builder);
            h.Client = h.Server.CreateSpaClient();
            return h;
        }

        private static StringContent Json(object body) =>
            new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        private static object PresignBody() => new { fileName = "movie.mp4", contentType = "video/mp4", sizeBytes = 1048576 };

        private static object CompleteBody(Guid jobId) =>
            new { jobId, key = $"sources/{jobId}/source.mp4", fileName = "movie.mp4", sizeBytes = 1048576, title = "T" };

        private static MultipartFormDataContent LegacyForm(string fileName = "movie.mp4", string contentType = "video/mp4",
            byte[]? bytes = null, (string name, string type, int size)? thumbnail = null)
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes ?? new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(file, "file", fileName);
            form.Add(new StringContent("Legacy title"), "title");
            form.Add(new StringContent("Legacy description"), "description");
            if (thumbnail is { } t)
            {
                var thumb = new ByteArrayContent(new byte[t.size]);
                thumb.Headers.ContentType = new MediaTypeHeaderValue(t.type);
                form.Add(thumb, "thumbnail", t.name);
            }
            return form;
        }

        // ── Authorization matrix ─────────────────────────────────────────────────────────────────

        public static IEnumerable<object[]> Matrix()
        {
            foreach (var route in new[] { "presign", "complete", "upload", "thumbnail", "status" })
            {
                yield return new object[] { route, As.Anonymous, HttpStatusCode.Unauthorized };
                yield return new object[] { route, As.Subscriber, HttpStatusCode.Forbidden };
            }
        }

        private static Task<HttpResponseMessage> Send(HttpClient client, string route) => route switch
        {
            "presign" => client.PostAsync("/Processing/presign", Json(PresignBody())),
            "complete" => client.PostAsync("/Processing/complete", Json(CompleteBody(Guid.NewGuid()))),
            "upload" => client.PostAsync("/Processing/upload", LegacyForm()),
            "thumbnail" => client.PostAsync($"/Processing/thumbnail/{Guid.NewGuid()}", LegacyForm()),
            "status" => client.GetAsync($"/Processing/{Guid.NewGuid()}"),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };

        private static string SchemeFor(string route) => route is "presign" or "complete" ? Bearer : Cookie;

        [Theory]
        [MemberData(nameof(Matrix))]
        public async Task Non_creators_are_refused_on_every_processing_route_and_nothing_is_written(string route, As identity, HttpStatusCode expected)
        {
            using var h = Host(identity, SchemeFor(route));

            var res = await Send(h.Client, route);

            Assert.Equal(expected, res.StatusCode);
            Assert.Empty(h.Repo.Created);
            Assert.Empty(h.Storage.Uploads);
            Assert.Empty(h.Storage.Presigned);
            Assert.Empty(h.Jobs.Created);
        }

        [Theory]
        [InlineData(As.Admin)]
        [InlineData(As.Creator)]
        public async Task Admin_and_creator_can_presign(As identity)
        {
            using var h = Host(identity, Bearer);

            var res = await h.Client.PostAsync("/Processing/presign", Json(PresignBody()));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var key = Assert.Single(h.Storage.Presigned);
            Assert.StartsWith("sources/", key);
            Assert.EndsWith("/source.mp4", key);
        }

        [Theory]
        [InlineData(As.Admin)]
        [InlineData(As.Creator)]
        public async Task Admin_and_creator_can_complete_and_the_job_is_enqueued_through_the_injected_client(As identity)
        {
            using var h = Host(identity, Bearer);
            var jobId = Guid.NewGuid();

            var res = await h.Client.PostAsync("/Processing/complete", Json(CompleteBody(jobId)));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var job = Assert.Single(h.Repo.Created);
            Assert.Equal(jobId, job.Id);
            Assert.Equal(ProcessingJobStatus.Queued, job.Status);
            Assert.Equal(CallerId, job.UploaderId);   // the caller's stored id (stac carries it upper-cased), never client input
            var enqueued = Assert.Single(h.Jobs.Created);
            Assert.Equal(typeof(VideoProcessingJob), enqueued.Type);
            Assert.Equal(nameof(VideoProcessingJob.ExecuteAsync), enqueued.Method.Name);
            Assert.Equal(jobId, enqueued.Args[0]);
        }

        [Theory]
        [InlineData(As.Admin)]
        [InlineData(As.Creator)]
        public async Task Admin_and_creator_pass_the_gate_on_the_cookie_routes(As identity)
        {
            using var h = Host(identity, Cookie);

            // Unknown ids: reaching the action and answering 404 is the proof the gate let the caller in.
            var status = await h.Client.GetAsync($"/Processing/{Guid.NewGuid()}");
            var thumb = await h.Client.PostAsync($"/Processing/thumbnail/{Guid.NewGuid()}", ThumbnailOnly("poster.jpg"));

            Assert.Equal(HttpStatusCode.NotFound, status.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, thumb.StatusCode);
        }

        private static MultipartFormDataContent ThumbnailOnly(string name)
        {
            var form = new MultipartFormDataContent();
            var img = new ByteArrayContent(new byte[] { 0xFF, 0xD8, 0xFF });
            img.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(img, "thumbnail", name);
            return form;
        }

        // ── Creator ownership ─────────────────────────────────────────────────────────────────────

        private const string OtherCreator = "bbbbbbbb-0000-0000-0000-00000000000b";

        private static Guid SeedFilm(Hosted h, string? ownerId)
        {
            var id = Guid.NewGuid();
            using var scope = h.Server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, Name = "n", Description = "d", Length = "00:00:05", ThumbnailName = "t.jpg", BlobUrl = "",
                CreatedOn = DateTimeOffset.UtcNow, OwnerId = ownerId,
            });
            db.SaveChanges();
            h.Creators.Owners[id] = ownerId;
            return id;
        }

        [Theory]
        [InlineData(OtherCreator)]
        [InlineData(null)] // unowned = admin-managed
        public async Task Creator_cannot_replace_the_thumbnail_of_a_film_they_do_not_own(string? owner)
        {
            using var h = Host(As.Creator, Cookie);
            var film = SeedFilm(h, owner);

            var res = await h.Client.PostAsync($"/Processing/thumbnail/{film}", ThumbnailOnly("poster.jpg"));

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Empty(h.Storage.Uploads);
        }

        [Fact]
        public async Task Creator_passes_the_ownership_check_on_their_own_films_thumbnail()
        {
            using var h = Host(As.Creator, Cookie);
            var film = SeedFilm(h, CallerId);

            var res = await h.Client.PostAsync($"/Processing/thumbnail/{film}", ThumbnailOnly("poster.jpg"));

            // Past the gate: the (no-op) normalizer leaves no output file, so the action reports its own
            // processing failure — anything but 403 proves ownership was accepted.
            Assert.NotEqual(HttpStatusCode.Forbidden, res.StatusCode);
        }

        [Fact]
        public async Task Creator_follows_only_their_own_upload_jobs_admin_follows_all()
        {
            using var creator = Host(As.Creator, Cookie);
            var mine = Guid.NewGuid();
            var theirs = Guid.NewGuid();
            await creator.Repo.CreateAsync(new ProcessingJob { Id = mine, UploaderId = CallerId });
            await creator.Repo.CreateAsync(new ProcessingJob { Id = theirs, UploaderId = OtherCreator });

            Assert.Equal(HttpStatusCode.OK, (await creator.Client.GetAsync($"/Processing/{mine}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await creator.Client.GetAsync($"/Processing/{theirs}")).StatusCode);

            using var admin = Host(As.Admin, Cookie);
            await admin.Repo.CreateAsync(new ProcessingJob { Id = theirs, UploaderId = OtherCreator });
            Assert.Equal(HttpStatusCode.OK, (await admin.Client.GetAsync($"/Processing/{theirs}")).StatusCode);
        }

        [Fact]
        public async Task An_uploader_unknown_to_the_store_is_recorded_as_no_owner_never_a_raw_claim()
        {
            using var h = Host(As.Creator, Bearer);
            h.Creators.Users.Clear();

            var res = await h.Client.PostAsync("/Processing/complete", Json(CompleteBody(Guid.NewGuid())));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Null(Assert.Single(h.Repo.Created).UploaderId);
        }

        // ── Scheme pinning: the right role on the WRONG credential is still anonymous ─────────────

        [Fact]
        public async Task An_admin_bearer_token_does_not_open_the_cookie_pinned_legacy_upload()
        {
            using var h = Host(As.Admin, Bearer);

            var res = await h.Client.PostAsync("/Processing/upload", LegacyForm());

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Empty(h.Storage.Uploads);
        }

        [Fact]
        public async Task An_admin_cookie_does_not_open_the_bearer_pinned_presign()
        {
            using var h = Host(As.Admin, Cookie);

            var res = await h.Client.PostAsync("/Processing/presign", Json(PresignBody()));

            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Empty(h.Storage.Presigned);
        }

        // ── Deprecated legacy multipart /upload ──────────────────────────────────────────────────

        [Theory]
        [InlineData(As.Admin)]
        [InlineData(As.Creator)]
        public async Task Legacy_upload_stores_the_source_creates_the_job_and_enqueues_the_transcode(As identity)
        {
            // The legacy action enqueues through the STATIC BackgroundJob.Enqueue (JobStorage.Current), not
            // the injected IBackgroundJobClient /complete uses — so give it a real in-memory Hangfire store.
            // Hangfire caches the static client (and with it the storage) on first use, so the store is one
            // process-wide instance; each test finds its own job by id.
            var storage = LegacyHangfireStorage.Value;
            using var h = Host(identity, Cookie);

            var res = await h.Client.PostAsync("/Processing/upload",
                LegacyForm(thumbnail: ("poster.png", "image/png", 16)));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            var jobId = Guid.Parse(body.GetProperty("jobId").GetString()!);
            Assert.Equal("Queued", body.GetProperty("status").GetString());
            Assert.Equal("TwoD", body.GetProperty("videoFormat").GetString());

            Assert.Equal(new[] { $"sources/{jobId}/source.mp4", $"sources/{jobId}/thumb.png" }, h.Storage.Uploads);
            var job = Assert.Single(h.Repo.Created);
            Assert.Equal(jobId, job.Id);
            Assert.Equal($"sources/{jobId}/source.mp4", job.SourceStoragePath);
            Assert.Equal($"sources/{jobId}/thumb.png", job.ThumbnailFileName);
            Assert.Equal("Legacy title", job.Title);
            Assert.Equal("Premium", job.VideoType);    // default when the form omits it
            Assert.Equal(8, job.SizeBytes);            // the real byte count, not a declaration
            Assert.Equal(CallerId, job.UploaderId);

            var queued = Assert.Single(storage.GetMonitoringApi().EnqueuedJobs("default", 0, 1000),
                j => j.Value.Job.Args.Count > 0 && Equals(j.Value.Job.Args[0], jobId));
            Assert.Equal(typeof(VideoProcessingJob), queued.Value.Job.Type);
            Assert.Equal(nameof(VideoProcessingJob.ExecuteAsync), queued.Value.Job.Method.Name);
            Assert.Empty(h.Jobs.Created);   // documents the split: the injected client is NOT used here
        }

        [Fact]
        public async Task Legacy_upload_without_a_file_is_400_and_writes_nothing()
        {
            using var h = Host(As.Admin, Cookie);
            var form = new MultipartFormDataContent { { new StringContent("t"), "title" }, { new StringContent("d"), "description" } };

            var res = await h.Client.PostAsync("/Processing/upload", form);

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Empty(h.Storage.Uploads);
            Assert.Empty(h.Repo.Created);
        }

        [Theory]
        [InlineData("payload.exe", "video/mp4", 400, UploadValidationError.ExtensionNotAllowed)]
        [InlineData("movie.mp4", "application/zip", 400, UploadValidationError.ContentTypeNotAllowed)]
        public async Task Legacy_upload_applies_the_same_admission_rules_as_presign(string fileName, string contentType, int status, string code)
        {
            using var h = Host(As.Creator, Cookie);

            var res = await h.Client.PostAsync("/Processing/upload", LegacyForm(fileName, contentType));

            Assert.Equal(status, (int)res.StatusCode);
            var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(code, body.GetProperty("code").GetString());
            Assert.Empty(h.Storage.Uploads);
            Assert.Empty(h.Repo.Created);
        }

        [Fact]
        public async Task Legacy_upload_over_the_instance_quota_is_409_before_anything_is_stored()
        {
            using var h = Host(As.Admin, Cookie, usedStorageBytes: UploadValidationOptions.DefaultStorageQuotaBytes);

            var res = await h.Client.PostAsync("/Processing/upload", LegacyForm());

            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(UploadValidationError.StorageQuotaExceeded, body.GetProperty("code").GetString());
            Assert.Empty(h.Storage.Uploads);
        }

        [Theory]
        [InlineData("poster.svg", "image/svg+xml", 16)]          // not an allowed poster type
        [InlineData("poster.jpg", "image/jpeg", 5 * 1024 * 1024 + 1)]  // over the 5 MB poster cap
        public async Task Legacy_upload_with_a_bad_thumbnail_rejects_the_whole_request(string name, string type, int size)
        {
            using var h = Host(As.Admin, Cookie);

            var res = await h.Client.PostAsync("/Processing/upload", LegacyForm(thumbnail: (name, type, size)));

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Empty(h.Storage.Uploads);   // the source was not stored either — no half-created job
            Assert.Empty(h.Repo.Created);
        }

        // ── fakes ────────────────────────────────────────────────────────────────────────────────

        public sealed class TestAuthOptions : AuthenticationSchemeOptions
        {
            public As Identity { get; set; }
            public string CredentialScheme { get; set; } = Bearer;
        }

        private sealed class TestAuthHandler : AuthenticationHandler<TestAuthOptions>
        {
            public TestAuthHandler(IOptionsMonitor<TestAuthOptions> o, ILoggerFactory l, UrlEncoder e) : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (Options.Identity == As.Anonymous || Scheme.Name != Options.CredentialScheme)
                    return Task.FromResult(AuthenticateResult.NoResult());

                var role = Options.Identity switch
                {
                    As.Admin => "admin",
                    As.Creator => "creator",
                    _ => "subscriber",
                };
                // Mirrors production: the stac (Bearer) carries the id UPPER-cased (JwtGenerator) and NO "sub" claim
                // (JwtBearer maps it away); the Identity cookie carries the id as stored (lower-case).
                var claims = new List<Claim>
                {
                    new(ClaimTypes.NameIdentifier, Scheme.Name == Bearer ? CallerId.ToUpperInvariant() : CallerId),
                    new(ClaimTypes.Role, role),
                };
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }

        internal sealed class FakeProcessingRepository : IProcessingRepository
        {
            public readonly List<ProcessingJob> Created = new();
            public long UsedBytes;
            public Task<ProcessingJob> CreateAsync(ProcessingJob job) { Created.Add(job); return Task.FromResult(job); }
            public Task<ProcessingJob?> GetAsync(Guid id) => Task.FromResult(Created.FirstOrDefault(j => j.Id == id));
            public Task<long> GetUsedStorageBytesAsync(CancellationToken ct = default) => Task.FromResult(UsedBytes);
            public Task SetStatusAsync(Guid id, ProcessingJobStatus status, string? errorMessage = null) => throw new NotImplementedException();
            public Task SetProgressAsync(Guid id, int percent) => throw new NotImplementedException();
            public Task MarkCompletedAsync(Guid id, Guid videoMetadataId) => throw new NotImplementedException();
            public Task<List<ProcessingJob>> GetInterruptedAsync() => throw new NotImplementedException();
        }

        internal sealed class FakeStorage : IVideoStorageProvider
        {
            public readonly List<string> Uploads = new();
            public readonly List<string> Presigned = new();
            public VideoFormat Format => VideoFormat.TwoD;
            public async Task UploadAsync(string storagePath, Stream content, string contentType, CancellationToken ct = default, long? contentLength = null)
            {
                await content.CopyToAsync(Stream.Null, ct);
                Uploads.Add(storagePath);
            }
            public string CreatePresignedPutUrl(string storagePath, string contentType, TimeSpan expiry)
            {
                Presigned.Add(storagePath);
                return $"https://r2.test.local/{storagePath}?sig=x";
            }
            public Task DeleteAsync(string storagePath, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default) => throw new NotImplementedException();
            public Task DeletePrefixAsync(string prefix, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Stream> DownloadAsync(string storagePath, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<string> GetSignedReadUrlAsync(string storagePath, TimeSpan expiry) => throw new NotImplementedException();
        }

        private sealed class FakeStorageResolver : IVideoStorageProviderResolver
        {
            private readonly FakeStorage _storage;
            public FakeStorageResolver(FakeStorage storage) => _storage = storage;
            public IVideoStorageProvider Resolve(VideoFormat format) => _storage;
        }

        private sealed class NoopThumbnails : IThumbnailGenerator
        {
            public Task GenerateFromVideoAsync(string sourcePath, string outputJpgPath, int? durationSeconds, CancellationToken ct) => throw new NotImplementedException();
            public Task NormalizeImageAsync(string inputImagePath, string outputJpgPath, CancellationToken ct) => throw new NotImplementedException();
        }

        internal sealed class RecordingJobClient : IBackgroundJobClient
        {
            public readonly List<Job> Created = new();
            public string Create(Job job, IState state) { Created.Add(job); return Guid.NewGuid().ToString(); }
            public bool ChangeState(string jobId, IState state, string expectedState) => throw new NotImplementedException();
        }
    }
}
