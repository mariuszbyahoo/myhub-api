namespace MyHub.VideoHosting.Contracts.Infrastructure.Storage
{
    /// <summary>
    /// Selects the storage provider for a video by its <see cref="VideoFormat"/> declaration.
    /// This is the clean seam that lets a second provider (Bunny for VR) be added later by
    /// simply registering another <see cref="IVideoStorageProvider"/>.
    /// </summary>
    public interface IVideoStorageProviderResolver
    {
        IVideoStorageProvider Resolve(VideoFormat format);
    }
}
