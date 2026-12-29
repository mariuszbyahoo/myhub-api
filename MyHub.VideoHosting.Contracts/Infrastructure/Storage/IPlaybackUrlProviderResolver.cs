namespace MyHub.VideoHosting.Contracts.Infrastructure.Storage
{
    /// <summary>
    /// Selects the playback-URL provider by <see cref="VideoFormat"/> (2D -> R2/Worker,
    /// VR -> future). Mirrors IVideoStorageProviderResolver so adding a provider is one
    /// DI registration.
    /// </summary>
    public interface IPlaybackUrlProviderResolver
    {
        IPlaybackUrlProvider Resolve(VideoFormat format);
    }
}
