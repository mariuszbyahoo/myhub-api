using MyHub.VideoHosting.API.Composition;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-149: the global exception handler at the real HTTP boundary. Self-hosts ONLY the handler seam
    // (UseMyHubExceptionHandling, exactly what Program.cs calls) in front of a test-only throwing terminal
    // middleware — no production route is made to throw. Production must answer with a bare ProblemDetails
    // (status, generic title, traceId) and still log the full exception; Development keeps the detail.
    public class ExceptionHandlingTests
    {
        private const string SecretMessage = "Storage:R2:PlaybackSigningSecret missing at C:\\srv\\myhub\\appsettings.json";

        private static (TestServer server, CapturingLoggerProvider logs) Host(string environment)
        {
            var logs = new CapturingLoggerProvider();
            var builder = new WebHostBuilder()
                .UseEnvironment(environment)
                .ConfigureLogging(l => l.AddProvider(logs))
                .ConfigureServices(services => services.AddRouting())
                .Configure((ctx, app) =>
                {
                    app.UseMyHubExceptionHandling(ctx.HostingEnvironment);
                    // Test-only seam: every request throws, with an inner exception, like a real failure.
                    app.Run(_ => throw new InvalidOperationException(SecretMessage, new ArgumentException("inner-detail")));
                });
            return (new TestServer(builder), logs);
        }

        [Fact]
        public async Task Production_returns_problem_details_without_exception_detail()
        {
            var (server, _) = Host("Production");
            using (server)
            using (var client = server.CreateClient())
            {
                var res = await client.GetAsync("/anything");
                var body = await res.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
                Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);

                // No message, stack, exception type or inner exception — not even a fragment.
                Assert.DoesNotContain("PlaybackSigningSecret", body);
                Assert.DoesNotContain("appsettings", body);
                Assert.DoesNotContain("InvalidOperationException", body);
                Assert.DoesNotContain("inner-detail", body);
                Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(" at ", body);

                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                Assert.Equal(500, root.GetProperty("status").GetInt32());
                Assert.Equal(ExceptionHandlingExtensions.GenericTitle, root.GetProperty("title").GetString());
                Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("traceId").GetString()));
                Assert.False(root.TryGetProperty("detail", out _));
                // Exactly the documented members, nothing else leaks in as an extension.
                foreach (var p in root.EnumerateObject())
                    Assert.Contains(p.Name, new[] { "type", "title", "status", "traceId" });
            }
        }

        [Fact]
        public async Task Production_still_logs_the_full_exception_server_side()
        {
            var (server, logs) = Host("Production");
            using (server)
            using (var client = server.CreateClient())
            {
                await client.GetAsync("/anything");
            }

            Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error
                && e.Exception is InvalidOperationException ex && ex.Message == SecretMessage
                && ex.InnerException?.Message == "inner-detail");
        }

        [Fact]
        public async Task Development_still_shows_the_exception_detail()
        {
            var (server, _) = Host("Development");
            using (server)
            using (var client = server.CreateClient())
            {
                var res = await client.GetAsync("/anything");
                var body = await res.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
                Assert.Contains("InvalidOperationException", body);
                Assert.Contains("PlaybackSigningSecret", body);
            }
        }

        private sealed record LogEntry(LogLevel Level, string Category, Exception? Exception);

        private sealed class CapturingLoggerProvider : ILoggerProvider
        {
            public ConcurrentQueue<LogEntry> Entries { get; } = new();
            public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
            public void Dispose() { }

            private sealed class Logger : ILogger
            {
                private readonly CapturingLoggerProvider _owner;
                private readonly string _category;
                public Logger(CapturingLoggerProvider owner, string category) { _owner = owner; _category = category; }
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                    => _owner.Entries.Enqueue(new LogEntry(logLevel, _category, exception));
            }
        }
    }
}
