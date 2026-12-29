using System.Net;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // R2 keys live under the processing-job id (videos/{jobId}/...), which differs from the metadata id that
    // /Playback keys off. Playback must resolve the key from the EXPLICIT JobId column, not by trusting the
    // job id embedded in the stored path. This seeds a row whose stored path embeds a DIFFERENT job id than
    // the JobId column, and proves the playback URL follows the explicit column.
    [Collection("app")]
    public class PlaybackMappingTests
    {
        private readonly AppFixture _app;
        public PlaybackMappingTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Playback_resolves_the_R2_key_from_the_explicit_JobId_not_the_stored_path()
        {
            var metadataId = Guid.NewGuid();
            var explicitJobId = Guid.NewGuid();
            var staleJobIdInPath = Guid.NewGuid();

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.VideosMetadata.Add(new VideoMetadata
                {
                    Id = metadataId,
                    JobId = explicitJobId,
                    // Deliberately embeds a DIFFERENT job id than the column — the old code would have used
                    // this; the new code must ignore the string and use JobId.
                    HlsMasterPlaylistPath = $"videos/{staleJobIdInPath}/master.m3u8",
                    Name = "vid", Description = "", Length = "", ThumbnailName = "", BlobUrl = "",
                    IsPublic = true, // anonymous playback so no auth needed
                    CreatedOn = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync();
            }

            var res = await _app.Client.GetAsync($"/Playback/{metadataId}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadAsStringAsync();

            Assert.Contains($"videos/{explicitJobId}/master.m3u8", body); // explicit JobId won
            Assert.DoesNotContain(staleJobIdInPath.ToString(), body);     // the path's embedded id was ignored
        }
    }
}
