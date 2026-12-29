using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // Presigned direct-to-R2 upload: presign returns a server-chosen key + a presigned PUT URL; complete
    // enqueues the transcode job for that key. Together they remove the through-API size ceiling.
    [Collection("app")]
    public class PresignedUploadTests
    {
        private readonly AppFixture _app;
        public PresignedUploadTests(AppFixture app) => _app = app;

        private HttpRequestMessage Post(string path, string json)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());
            return req;
        }

        [Fact]
        public async Task Presign_returns_a_server_chosen_key_and_a_presigned_url()
        {
            var res = await _app.Client.SendAsync(Post("/Processing/presign", "{\"fileName\":\"movie.mp4\",\"contentType\":\"video/mp4\",\"sizeBytes\":1048576}"));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var jobId = root.GetProperty("jobId").GetGuid();
            var key = root.GetProperty("key").GetString()!;
            var url = root.GetProperty("url").GetString()!;

            Assert.Equal($"sources/{jobId}/source.mp4", key); // SERVER chose it, under the job id
            Assert.StartsWith("https://", url);
            Assert.Contains($"sources/{jobId}/source.mp4", url); // presigned URL targets that exact key
        }

        private long EnqueuedCount()
        {
            using var scope = _app.NewScope();
            return scope.ServiceProvider.GetRequiredService<IMonitoringApi>().EnqueuedCount("default");
        }

        [Fact]
        public async Task Complete_creates_the_job_and_enqueues_the_transcode_for_that_key()
        {
            var jobId = Guid.NewGuid();
            var key = $"sources/{jobId}/source.mp4";
            var before = EnqueuedCount();

            var body = $"{{\"jobId\":\"{jobId}\",\"key\":\"{key}\",\"sizeBytes\":1048576,\"title\":\"t\",\"videoType\":\"Premium\",\"videoFormat\":\"TwoD\"}}";
            var res = await _app.Client.SendAsync(Post("/Processing/complete", body));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var job = await db.ProcessingJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId);
                Assert.NotNull(job);
                Assert.Equal(key, job!.SourceStoragePath);           // job wired to the presigned key
                Assert.Equal(ProcessingJobStatus.Queued, job.Status);
            }

            Assert.True(EnqueuedCount() > before, "no transcode job was enqueued to Hangfire"); // real enqueue
        }

        [Fact]
        public async Task Complete_rejects_a_key_that_does_not_match_the_job_id()
        {
            var jobId = Guid.NewGuid();
            var body = $"{{\"jobId\":\"{jobId}\",\"key\":\"sources/{Guid.NewGuid()}/source.mp4\"}}";
            var res = await _app.Client.SendAsync(Post("/Processing/complete", body));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        [Fact]
        public async Task Presign_and_complete_carry_the_VR_fields_and_the_thumbnail_direct_to_R2()
        {
            // VR reconcile: presign a VR source + a poster; complete carries stereo/screen/is3d + the
            // thumbnail key onto the job (so the VR ladder + descriptor + poster all work via the
            // direct-to-R2 flow, never through the API body).
            var presignRes = await _app.Client.SendAsync(Post("/Processing/presign",
                "{\"fileName\":\"vr.mp4\",\"contentType\":\"video/mp4\",\"sizeBytes\":1048576,\"videoFormat\":\"VR\",\"thumbnailFileName\":\"poster.jpg\"}"));
            Assert.Equal(HttpStatusCode.OK, presignRes.StatusCode);
            using var pdoc = JsonDocument.Parse(await presignRes.Content.ReadAsStringAsync());
            var proot = pdoc.RootElement;
            var jobId = proot.GetProperty("jobId").GetGuid();
            var key = proot.GetProperty("key").GetString()!;
            var thumbnailKey = proot.GetProperty("thumbnailKey").GetString()!;
            Assert.Equal($"sources/{jobId}/source.mp4", key);          // source presigned to R2
            Assert.Equal($"sources/{jobId}/thumb.jpg", thumbnailKey);  // poster presigned to R2 too
            Assert.Contains($"sources/{jobId}/thumb.jpg", proot.GetProperty("thumbnailUrl").GetString());

            var body = $"{{\"jobId\":\"{jobId}\",\"key\":\"{key}\",\"thumbnailKey\":\"{thumbnailKey}\",\"sizeBytes\":1048576," +
                       "\"title\":\"vr\",\"videoType\":\"Premium\",\"videoFormat\":\"VR\"," +
                       "\"stereoMode\":\"sbs\",\"screenType\":\"dome\"}"; // is3d omitted -> defaults true for VR
            var completeRes = await _app.Client.SendAsync(Post("/Processing/complete", body));
            Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);

            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = await db.ProcessingJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId);
            Assert.NotNull(job);
            Assert.Equal(MyHub.VideoHosting.Contracts.Infrastructure.Storage.VideoFormat.VR, job!.VideoFormat);
            Assert.Equal("sbs", job.StereoMode);
            Assert.Equal("dome", job.ScreenType);
            Assert.True(job.Is3d);                          // omitted -> defaulted to stereoscopic for VR
            Assert.Equal(thumbnailKey, job.ThumbnailFileName); // poster key rode the flow
        }

        // ── Admission control: nothing gets a signed PUT URL until the declaration passes the allowlist,
        // the per-file cap and the instance storage quota. Each refusal carries its own machine-readable
        // code so the SPA can tell them apart.

        private static async Task<string> CodeOf(HttpResponseMessage res)
        {
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("code").GetString()!;
        }

        [Theory]
        [InlineData("{\"fileName\":\"payload.exe\",\"contentType\":\"video/mp4\",\"sizeBytes\":1048576}", HttpStatusCode.BadRequest, "upload_extension_not_allowed")]
        [InlineData("{\"fileName\":\"movie\",\"contentType\":\"video/mp4\",\"sizeBytes\":1048576}", HttpStatusCode.BadRequest, "upload_extension_not_allowed")]
        [InlineData("{\"fileName\":\"movie.mp4\",\"contentType\":\"application/zip\",\"sizeBytes\":1048576}", HttpStatusCode.BadRequest, "upload_content_type_not_allowed")]
        [InlineData("{\"fileName\":\"movie.mp4\",\"contentType\":\"video/mp4\"}", HttpStatusCode.BadRequest, "upload_size_required")]
        [InlineData("{\"fileName\":\"movie.mp4\",\"contentType\":\"video/mp4\",\"sizeBytes\":0}", HttpStatusCode.BadRequest, "upload_size_required")]
        // 10 GiB + 1 byte — one over the default cap.
        [InlineData("{\"fileName\":\"movie.mp4\",\"contentType\":\"video/mp4\",\"sizeBytes\":10737418241}", HttpStatusCode.RequestEntityTooLarge, "upload_file_too_large")]
        [InlineData("{\"fileName\":\"movie.mp4\",\"contentType\":\"video/mp4\",\"sizeBytes\":1048576,\"thumbnailFileName\":\"poster.svg\"}", HttpStatusCode.BadRequest, "upload_thumbnail_extension_not_allowed")]
        [InlineData("{\"fileName\":\"movie.mp4\",\"contentType\":\"video/mp4\",\"sizeBytes\":1048576,\"thumbnailFileName\":\"poster.jpg\",\"thumbnailContentType\":\"text/html\"}", HttpStatusCode.BadRequest, "upload_thumbnail_content_type_not_allowed")]
        public async Task Presign_refuses_an_inadmissible_declaration(string json, HttpStatusCode expectedStatus, string expectedCode)
        {
            var res = await _app.Client.SendAsync(Post("/Processing/presign", json));
            Assert.Equal(expectedStatus, res.StatusCode);
            Assert.Equal(expectedCode, await CodeOf(res));
        }

        [Fact]
        public async Task Presign_refuses_an_upload_that_would_breach_the_instance_storage_quota()
        {
            // Seed the quota full (the default is 500 GiB of accepted source bytes), then ask for one more
            // gigabyte. Removed again in the finally so the shared app fixture is left as it was found.
            var hog = new ProcessingJob
            {
                Id = Guid.NewGuid(),
                SourceFileName = "hog.mp4",
                SourceStoragePath = "sources/hog/source.mp4",
                Status = ProcessingJobStatus.Completed,
                SizeBytes = 500L * 1024 * 1024 * 1024
            };
            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ProcessingJobs.Add(hog);
                await db.SaveChangesAsync();
            }
            try
            {
                var res = await _app.Client.SendAsync(Post("/Processing/presign",
                    "{\"fileName\":\"movie.mp4\",\"contentType\":\"video/mp4\",\"sizeBytes\":1073741824}"));
                Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
                Assert.Equal("upload_storage_quota_exceeded", await CodeOf(res));
            }
            finally
            {
                using var scope = _app.NewScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ProcessingJobs.Remove(await db.ProcessingJobs.FirstAsync(j => j.Id == hog.Id));
                await db.SaveChangesAsync();
            }
        }

        [Fact]
        public async Task Complete_re_checks_admission_so_a_job_cannot_skip_presign()
        {
            // A caller that never called /presign, inventing a key for a file type the allowlist refuses.
            var jobId = Guid.NewGuid();
            var body = $"{{\"jobId\":\"{jobId}\",\"key\":\"sources/{jobId}/source.exe\",\"sizeBytes\":1048576}}";
            var res = await _app.Client.SendAsync(Post("/Processing/complete", body));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("upload_extension_not_allowed", await CodeOf(res));

            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.ProcessingJobs.AnyAsync(j => j.Id == jobId)); // no job was created
        }

        [Fact]
        public async Task Complete_persists_the_declared_size_for_quota_accounting()
        {
            var jobId = Guid.NewGuid();
            var body = $"{{\"jobId\":\"{jobId}\",\"key\":\"sources/{jobId}/source.mp4\",\"sizeBytes\":2097152,\"title\":\"t\"}}";
            var res = await _app.Client.SendAsync(Post("/Processing/complete", body));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = await db.ProcessingJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.Equal(2097152, job.SizeBytes);
        }
    }
}
