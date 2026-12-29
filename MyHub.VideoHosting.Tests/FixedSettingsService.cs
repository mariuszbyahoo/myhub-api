using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Settings;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>An <see cref="ISettingsService"/> that always returns the given settings (default: a fresh instance's).</summary>
    internal sealed class FixedSettingsService : ISettingsService
    {
        private readonly MyHubSettingsModel _model;
        public FixedSettingsService(MyHubSettingsModel? model = null) => _model = model ?? new MyHubSettingsModel();
        public MyHubSettingsModel Get() => _model;
        public Task Update(MyHubSettingsModel model) => throw new NotSupportedException();
    }
}
