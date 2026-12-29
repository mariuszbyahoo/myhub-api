using System;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// A <see cref="TimeProvider"/> that follows the real clock until a test pins it (<see cref="Set"/>), then stands
    /// still until the test moves it. Following real time by default keeps Identity's own time checks (TOTP windows,
    /// token lifetimes) as they are in the tests that do not care about the clock.
    /// </summary>
    public sealed class TestClock : TimeProvider
    {
        public static readonly DateTimeOffset Start = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

        private DateTimeOffset? _pinned;

        public DateTime UtcNow => GetUtcNow().UtcDateTime;

        public override DateTimeOffset GetUtcNow() => _pinned ?? DateTimeOffset.UtcNow;

        public TestClock Set(DateTimeOffset at)
        {
            _pinned = at;
            return this;
        }

        public TestClock Advance(TimeSpan by) => Set(GetUtcNow().Add(by));
    }
}
