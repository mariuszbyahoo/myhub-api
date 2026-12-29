using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyHub.VideoHosting.Infrastructure.Storage
{
    public class PlaybackUrlProviderResolver : IPlaybackUrlProviderResolver
    {
        private readonly IReadOnlyDictionary<VideoFormat, IPlaybackUrlProvider> _providers;

        public PlaybackUrlProviderResolver(IEnumerable<IPlaybackUrlProvider> providers)
        {
            _providers = providers.ToDictionary(p => p.Format);
        }

        public IPlaybackUrlProvider Resolve(VideoFormat format)
        {
            if (_providers.TryGetValue(format, out var provider)) return provider;
            throw new NotSupportedException($"No playback-URL provider is registered for format '{format}'.");
        }
    }
}
