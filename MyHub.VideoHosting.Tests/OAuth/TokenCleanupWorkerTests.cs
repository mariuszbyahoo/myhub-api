using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.Domain.BackgroundWorkers.MyHub.VideoHosting.Domain.Services;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MyHub.VideoHosting.Tests.OAuth
{
    // TokenCleanupWorker resilience (KAN-173): a sweep that throws must be logged and retried after a
    // backoff, without the exception escaping ExecuteAsync — which, under the default
    // BackgroundServiceExceptionBehavior.StopHost, would stop the whole API host.
    public class TokenCleanupWorkerTests
    {
        [Fact]
        public async Task Failing_sweep_is_logged_and_retried_and_the_host_keeps_running()
        {
            var service = new ThrowOnceAuthorizationCodeService();
            var logger = new CapturingLogger();

            using var host = new HostBuilder()
                .ConfigureServices(s =>
                {
                    s.AddScoped<IAuthorizationCodeService>(_ => service);
                    s.AddHostedService(sp => new TokenCleanupWorker(
                        sp.GetRequiredService<IServiceScopeFactory>(), logger,
                        TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100)));
                })
                .Build();

            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            await host.StartAsync();

            var finished = await Task.WhenAny(service.SecondCallCompleted.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(service.SecondCallCompleted.Task, finished);

            Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
            var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
            Assert.IsType<InvalidOperationException>(error.Exception);

            await host.StopAsync();
        }

        [Fact]
        public async Task Worker_stops_promptly_when_cancelled_during_backoff()
        {
            var service = new ThrowOnceAuthorizationCodeService();
            var logger = new CapturingLogger();

            using var host = new HostBuilder()
                .ConfigureServices(s =>
                {
                    s.AddScoped<IAuthorizationCodeService>(_ => service);
                    // Long backoff: the stop below must interrupt it rather than wait it out.
                    s.AddHostedService(sp => new TokenCleanupWorker(
                        sp.GetRequiredService<IServiceScopeFactory>(), logger,
                        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10)));
                })
                .Build();

            await host.StartAsync();
            var firstCall = await Task.WhenAny(service.FirstCallCompleted.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(service.FirstCallCompleted.Task, firstCall);

            var stop = host.StopAsync();
            var stopped = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(stop, stopped);
            await stop; // surfaces any exception from the worker
            Assert.Equal(1, service.Calls);
        }

        private sealed class ThrowOnceAuthorizationCodeService : IAuthorizationCodeService
        {
            private int _calls;
            public int Calls => Volatile.Read(ref _calls);
            public TaskCompletionSource FirstCallCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource SecondCallCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task ClearExpiredAuthorizationCodes()
            {
                var n = Interlocked.Increment(ref _calls);
                if (n == 1)
                {
                    FirstCallCompleted.TrySetResult();
                    throw new InvalidOperationException("simulated DB failure");
                }
                if (n == 2) SecondCallCompleted.TrySetResult();
                return Task.CompletedTask;
            }

            public Task<string> GenerateAuthorizationCode(string client_id, string userId, string redirect_uri, string code_challenge, string code_challenge_method)
                => throw new NotSupportedException();
            public Task<MyHubUserDto> GetUserByAuthCodeAsync(string code) => throw new NotSupportedException();
            public Task<bool> RedeemAuthorizationCodeAsync(string code) => throw new NotSupportedException();
        }

        private sealed class CapturingLogger : ILogger<TokenCleanupWorker>
        {
            private readonly ConcurrentQueue<(LogLevel Level, Exception? Exception)> _entries = new();
            public (LogLevel Level, Exception? Exception)[] Entries => _entries.ToArray();

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => _entries.Enqueue((logLevel, exception));
        }
    }
}
