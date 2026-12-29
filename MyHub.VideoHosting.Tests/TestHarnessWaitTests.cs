using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>KAN-260: the wait must see a consumed message and must give up at its own deadline.</summary>
    public class TestHarnessWaitTests
    {
        public record Ping;

        public class PingConsumer : IConsumer<Ping>
        {
            public Task Consume(ConsumeContext<Ping> context) => Task.CompletedTask;
        }

        // The harness's own give-up times. Far above the short deadlines below, so a wait that is governed by the
        // harness (the blocking Consumed.Select) instead of the deadline overshoots visibly.
        private static readonly TimeSpan HarnessPatience = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan ShortDeadline = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan Overshoot = TimeSpan.FromSeconds(8);

        private static async Task WithHarness(Func<ITestHarness, Task> act)
        {
            await using var provider = new ServiceCollection()
                .AddMassTransitTestHarness(x =>
                {
                    x.SetTestTimeouts(HarnessPatience, HarnessPatience);
                    x.AddConsumer<PingConsumer>();
                })
                .BuildServiceProvider();
            var harness = provider.GetRequiredService<ITestHarness>();
            await harness.Start();
            try
            {
                await act(harness);
            }
            finally
            {
                await harness.Stop().WaitAsync(TimeSpan.FromSeconds(15));
            }
        }

        private static Task Publish(ITestHarness harness, Guid id) =>
            harness.Bus.Publish(new Ping(), ctx => ctx.MessageId = id);

        [Fact(Timeout = 60_000)]
        public Task A_message_consumed_while_waiting_is_seen() => WithHarness(async harness =>
        {
            var id = NewId.NextGuid();
            var wait = harness.WaitForConsumed<Ping>(id);
            Assert.False(wait.IsCompleted); // nothing published yet: waiting, and not on the caller's thread

            await Publish(harness, id);

            Assert.True(await wait);
        });

        [Fact(Timeout = 60_000)]
        public Task A_message_that_is_never_consumed_gives_false_at_the_deadline() => WithHarness(async harness =>
        {
            var clock = Stopwatch.StartNew();

            Assert.False(await harness.WaitForConsumed<Ping>(NewId.NextGuid(), ShortDeadline));

            Assert.InRange(clock.Elapsed, ShortDeadline / 2, Overshoot);
        });

        [Fact(Timeout = 60_000)]
        public Task A_zero_deadline_reports_what_is_already_recorded_without_waiting() => WithHarness(async harness =>
        {
            var consumed = NewId.NextGuid();
            await Publish(harness, consumed);
            Assert.True(await harness.WaitForConsumed<Ping>(consumed));
            var clock = Stopwatch.StartNew();

            Assert.True(await harness.WaitForConsumed<Ping>(consumed, TimeSpan.Zero));
            Assert.False(await harness.WaitForConsumed<Ping>(NewId.NextGuid(), TimeSpan.Zero));

            Assert.True(clock.Elapsed < Overshoot, $"took {clock.Elapsed}");
        });

        [Fact(Timeout = 60_000)]
        public Task Two_ids_are_told_apart() => WithHarness(async harness =>
        {
            var first = NewId.NextGuid();
            var second = NewId.NextGuid();
            await Publish(harness, first);

            Assert.True(await harness.WaitForConsumed<Ping>(first));
            Assert.False(await harness.WaitForConsumed<Ping>(second, ShortDeadline));

            await Publish(harness, second);
            Assert.True(await harness.WaitForConsumed<Ping>(second));
        });
    }
}
