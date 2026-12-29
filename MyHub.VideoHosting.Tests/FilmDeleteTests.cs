using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Deleting a film must remove its R2 storage, not just the DB row. Regression for the orphan bug:
    /// the old inert Azure no-op left videos/{jobId}/* and thumbnails/{metadataId}.jpg in R2 forever.
    /// Also pins the id split (video tree = jobId, poster = metadataId) and fail-loud ordering.
    /// The entitlement repository is passed as null: the delete path never reads it (it is only used to
    /// stamp FilmTileDto.Owned on the listing), so a null here would fail loud if that ever changed.
    /// </summary>
    public class FilmDeleteTests
    {
        private static readonly Guid MetaId = Guid.Parse("0a784f00-4461-488b-82cd-356ced960519");
        private const string JobId = "478e7808-53f4-4dfb-b31c-4edfc76b412e";

        [Fact]
        public async Task Delete_removes_the_R2_video_prefix_and_poster_then_the_metadata()
        {
            var provider = new RecordingProvider();
            var repo = new FakeRepo(new VideoMetadataDto(MetaId, "v", "d", "00:00:05", $"{MetaId}.jpg",
                $"videos/{JobId}/master.m3u8", DateTimeOffset.UtcNow));
            var svc = new FilmService(repo, new FixedResolver(provider), null!);

            await svc.DeleteVideoBlobWithMetadata(MetaId);

            Assert.Contains($"videos/{JobId}/", provider.DeletedPrefixes);   // whole HLS tree (jobId)
            Assert.Contains($"thumbnails/{MetaId}.jpg", provider.DeletedKeys); // poster (metadataId)
            Assert.True(repo.MetadataDeleted);
        }

        [Fact]
        public async Task Delete_fails_loud_and_keeps_the_row_when_R2_delete_errors()
        {
            var provider = new RecordingProvider { ThrowOnPrefix = true };
            var repo = new FakeRepo(new VideoMetadataDto(MetaId, "v", "d", "00:00:05", $"{MetaId}.jpg",
                $"videos/{JobId}/master.m3u8", DateTimeOffset.UtcNow));
            var svc = new FilmService(repo, new FixedResolver(provider), null!);

            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DeleteVideoBlobWithMetadata(MetaId));
            // R2 is cleared BEFORE the row — a storage failure must not delete the metadata (no silent orphan).
            Assert.False(repo.MetadataDeleted);
        }

        [Fact]
        public async Task Delete_of_unknown_video_is_a_no_op()
        {
            var provider = new RecordingProvider();
            var repo = new FakeRepo(null);
            var svc = new FilmService(repo, new FixedResolver(provider), null!);

            await svc.DeleteVideoBlobWithMetadata(MetaId);

            Assert.Empty(provider.DeletedPrefixes);
            Assert.False(repo.MetadataDeleted);
        }

        private sealed class RecordingProvider : IVideoStorageProvider
        {
            public List<string> DeletedPrefixes { get; } = new();
            public List<string> DeletedKeys { get; } = new();
            public bool ThrowOnPrefix { get; set; }
            public VideoFormat Format => VideoFormat.TwoD;
            public Task DeletePrefixAsync(string prefix, CancellationToken ct = default)
            {
                if (ThrowOnPrefix) throw new InvalidOperationException("R2 delete failed");
                DeletedPrefixes.Add(prefix);
                return Task.CompletedTask;
            }
            public Task DeleteAsync(string storagePath, CancellationToken ct = default) { DeletedKeys.Add(storagePath); return Task.CompletedTask; }
            public Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default) => throw new NotImplementedException();
            public Task UploadAsync(string s, Stream c, string t, CancellationToken ct = default, long? l = null) => throw new NotImplementedException();
            public string CreatePresignedPutUrl(string s, string t, TimeSpan e) => throw new NotImplementedException();
            public Task<Stream> DownloadAsync(string s, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<string> GetSignedReadUrlAsync(string s, TimeSpan e) => throw new NotImplementedException();
        }

        private sealed class FixedResolver : IVideoStorageProviderResolver
        {
            private readonly IVideoStorageProvider _p;
            public FixedResolver(IVideoStorageProvider p) => _p = p;
            public IVideoStorageProvider Resolve(VideoFormat format) => _p;
        }

        private sealed class FakeRepo : IFilmsRepository
        {
            private readonly VideoMetadataDto _meta;
            public bool MetadataDeleted { get; private set; }
            public FakeRepo(VideoMetadataDto meta) => _meta = meta;
            public Task<VideoMetadataDto> GetVideoMetadata(Guid videoId) => Task.FromResult(_meta);
            public Task<VideoMetadataDto> GetVideoMetadata(Guid videoId, string? viewerUserId) => Task.FromResult(_meta);
            public Task DeleteVideoMetadata(Guid id) { MetadataDeleted = true; return Task.CompletedTask; }
            public Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null) => throw new NotImplementedException();
            public Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string search, int pageNumber, int pageSize, bool marketingOnly = false, MyHub.VideoHosting.Contracts.Enums.CatalogSort sort = default, string? viewerUserId = null) => throw new NotImplementedException();
            public Task<VideoMetadataDto> SaveVideoMetadata(VideoMetadataDto metadata) => throw new NotImplementedException();
            public Task<bool> SetCommentsEnabled(Guid videoId, bool enabled) => throw new NotImplementedException();
            public Task<VideoMetadataDto> EditVideoMetadata(VideoMetadataDto metadata) => throw new NotImplementedException();
            public Task<bool> SetAccessFlags(Guid videoId, bool isPublic, bool includedInSubscription, bool? freeForRegistered = null) => throw new NotImplementedException();
        }
    }
}
