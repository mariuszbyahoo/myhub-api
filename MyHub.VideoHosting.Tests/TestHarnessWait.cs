using MassTransit.Testing;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Deterministic "was this message consumed" wait for the MassTransit test harness. Consumed.Any(filter)
    /// gives up as soon as the bus has been idle for the harness's ~1 s inactivity window, so a slow consumer
    /// path (e.g. the duplicate-claim EF in-memory key clash on a cold run) reads as "never consumed" and the
    /// test flakes. This polls for the specific message id against a hard deadline instead (KAN-172, KAN-202).
    /// Never wait with the synchronous Consumed.Select: it unregisters from the inactivity token while holding the
    /// list lock that the token's callback needs, so a message arriving as the token fires deadlocks both (KAN-260).
    /// </summary>
    internal static class TestHarnessWait
    {
        public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(15);

        public static async Task<bool> WaitForConsumed<T>(this ITestHarness harness, Guid messageId, TimeSpan? deadline = null)
            where T : class
        {
            using var cts = new CancellationTokenSource(deadline ?? DefaultDeadline);
            while (!cts.IsCancellationRequested)
            {
                if (await harness.Consumed.Any<T>(x => x.Context.MessageId == messageId, cts.Token))
                    return true;
                // Once the bus has gone idle, Any returns at once; pause between the looks.
                await Task.Delay(50);
            }
            // With a cancelled token Any only looks at what is already recorded.
            return await harness.Consumed.Any<T>(x => x.Context.MessageId == messageId, cts.Token);
        }
    }
}
