using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyHub.VideoHosting.Infrastructure.Storage
{
    /// <summary>
    /// Routes to the correct <see cref="IVideoStorageProvider"/> by <see cref="VideoFormat"/>.
    /// All registered providers are injected; the map is keyed on each provider's Format, so
    /// adding a new provider (e.g. a real Bunny VR provider) requires only a DI registration.
    /// </summary>
    public class VideoStorageProviderResolver : IVideoStorageProviderResolver
    {
        private readonly IReadOnlyDictionary<VideoFormat, IVideoStorageProvider> _providers;

        public VideoStorageProviderResolver(IEnumerable<IVideoStorageProvider> providers)
        {
            _providers = providers.ToDictionary(p => p.Format);
        }

        public IVideoStorageProvider Resolve(VideoFormat format)
        {
            if (_providers.TryGetValue(format, out var provider)) return provider;
            throw new NotSupportedException($"No video storage provider is registered for format '{format}'.");
        }
    }
}
