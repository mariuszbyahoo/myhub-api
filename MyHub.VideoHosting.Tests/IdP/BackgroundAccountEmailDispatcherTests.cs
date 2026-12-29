using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.DTOs.Email;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-236: the off-request-path mail dispatcher. Failure logging is in
    // AccountRegistrationControllerTests.Background_dispatcher_never_throws_and_logs_a_failed_or_throwing_send_as_an_error.
    public class BackgroundAccountEmailDispatcherTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        private sealed class Host : IDisposable
        {
            public ErrorLog Logs { get; } = new();
            public ServiceProvider Services { get; }
            public BackgroundAccountEmailDispatcher Dispatcher { get; }

            public Host()
            {
                var services = new ServiceCollection().AddLogging(b => b.AddProvider(Logs));
                services.AddScoped<IEmailService, ScopedEmail>();
                Services = services.BuildServiceProvider();
                Dispatcher = new BackgroundAccountEmailDispatcher(
                    Services.GetRequiredService<IServiceScopeFactory>(), Services.GetRequiredService<ILogger<BackgroundAccountEmailDispatcher>>());
            }

            public void Dispose() => Services.Dispose();
        }

        [Fact]
        public async Task A_successful_send_runs_with_an_email_service_and_logs_no_error()
        {
            using var host = new Host();
            var sent = new TaskCompletionSource<IEmailService>(TaskCreationOptions.RunContinuationsAsynchronously);

            await host.Dispatcher.DispatchAsync("account-activation", email => { sent.SetResult(email); return Task.FromResult(true); });

            Assert.IsType<ScopedEmail>(await sent.Task.WaitAsync(Wait));
            await Task.Delay(50);
            Assert.Empty(host.Logs.Errors);
        }

        [Fact]
        public async Task Dispatch_returns_before_a_slow_send_finishes()
        {
            using var host = new Host();
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var dispatch = host.Dispatcher.DispatchAsync("slow", async _ => { var r = await release.Task; finished.SetResult(); return r; });

            Assert.True(dispatch.IsCompletedSuccessfully);
            Assert.False(finished.Task.IsCompleted);
            release.SetResult(true);
            await finished.Task.WaitAsync(Wait);
        }

        [Fact]
        public async Task Each_dispatch_gets_its_own_scope()
        {
            using var host = new Host();
            var seen = new ConcurrentBag<IEmailService>();
            var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Func<IEmailService, Task<bool>> send = email =>
            {
                seen.Add(email);
                if (seen.Count == 2) both.TrySetResult();
                return Task.FromResult(true);
            };
            await host.Dispatcher.DispatchAsync("a", send);
            await host.Dispatcher.DispatchAsync("b", send);

            await both.Task.WaitAsync(Wait);
            var instances = seen.ToArray();
            Assert.NotSame(instances[0], instances[1]);
        }

        [Fact]
        public async Task A_send_that_cannot_resolve_the_email_service_is_logged_not_thrown()
        {
            var logs = new ErrorLog();
            using var sp = new ServiceCollection().AddLogging(b => b.AddProvider(logs)).BuildServiceProvider();
            var dispatcher = new BackgroundAccountEmailDispatcher(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<BackgroundAccountEmailDispatcher>>());

            await dispatcher.DispatchAsync("no-smtp", _ => Task.FromResult(true));

            var deadline = DateTime.UtcNow + Wait;
            while (logs.Errors.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Contains(logs.Errors, m => m.Contains("no-smtp"));
        }

        private sealed class ScopedEmail : IEmailService
        {
            public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName) => Task.FromResult(true);
            public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink) => Task.FromResult(true);
            public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink) => Task.FromResult(true);
            public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink) => Task.FromResult(true);
            public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null) => Task.FromResult(true);
        }

        private sealed class ErrorLog : ILoggerProvider
        {
            private readonly ConcurrentQueue<string> _errors = new();
            public IReadOnlyCollection<string> Errors => _errors.ToArray();
            public ILogger CreateLogger(string categoryName) => new Logger(_errors);
            public void Dispose() { }

            private sealed class Logger : ILogger
            {
                private readonly ConcurrentQueue<string> _errors;
                public Logger(ConcurrentQueue<string> errors) => _errors = errors;
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    if (logLevel >= LogLevel.Error) _errors.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
