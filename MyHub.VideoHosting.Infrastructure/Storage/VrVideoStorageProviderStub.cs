using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Storage
{
    /// <summary>
    /// Defined seam for the VR storage path (intended future provider: Bunny). Deliberately not
    /// implemented for the SFW MVP — 2D -> Cloudflare R2 is the shipping path. Registering a real
    /// Bunny provider with <c>Format = VideoFormat.VR</c> later will transparently replace this
    /// via <see cref="IVideoStorageProviderResolver"/>.
    /// </summary>
    public class VrVideoStorageProviderStub : IVideoStorageProvider
    {
        public VideoFormat Format => VideoFormat.VR;

        private static NotSupportedException NotYetImplemented() => new NotSupportedException(
            "VR video storage (Bunny) is not implemented yet. This is a defined seam; the 2D -> Cloudflare R2 path is the MVP.");

        public Task UploadAsync(string storagePath, Stream content, string contentType, CancellationToken ct = default, long? contentLength = null)
            => throw NotYetImplemented();

        public string CreatePresignedPutUrl(string storagePath, string contentType, TimeSpan expiry)
            => throw NotYetImplemented();

        public Task DeleteAsync(string storagePath, CancellationToken ct = default)
            => throw NotYetImplemented();

        public Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default)
            => throw NotYetImplemented();

        public Task DeletePrefixAsync(string prefix, CancellationToken ct = default)
            => throw NotYetImplemented();

        public Task<Stream> DownloadAsync(string storagePath, CancellationToken ct = default)
            => throw NotYetImplemented();

        public Task<string> GetSignedReadUrlAsync(string storagePath, TimeSpan expiry)
            => throw NotYetImplemented();
    }
}
