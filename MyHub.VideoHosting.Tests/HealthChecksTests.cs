using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MyHub.StripeEvents.DTOs;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.API.Health;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // /health must (1) fail when RabbitMQ is down — the silent-consumer blind spot, (2) never leak connection
    // strings / hostnames / exception text, (3) keep /health/live dependency-free, and (4) turn a hung
    // dependency into a fast failure instead of a hung probe.
    public class HealthChecksTests
    {
        private const string LeakyMessage = "Host=db;Username=ccadmin;Password=super-secret-password";

        // ---- The HTTP surface ----

        [Fact]
        public async Task Health_is_200_with_every_check_healthy()
        {
            await using var app = await StartApp(failing: false);
            var response = await app.GetTestClient().GetAsync("/health");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("{\"status\":\"Healthy\",\"checks\":{\"postgres\":\"Healthy\",\"rabbitmq\":\"Healthy\",\"r2\":\"Healthy\"}}",
                await response.Content.ReadAsStringAsync());
        }

        [Theory]
        [InlineData("/health")]
        [InlineData("/health/ready")]
        public async Task A_failing_dependency_gives_503_and_leaks_nothing(string path)
        {
            await using var app = await StartApp(failing: true);
            var response = await app.GetTestClient().GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("\"rabbitmq\":\"Unhealthy\"", body);
            Assert.DoesNotContain("super-secret", body);
            Assert.DoesNotContain("Host=", body);
            Assert.DoesNotContain("rabbitmq://", body);
            Assert.DoesNotContain("Exception", body);
            Assert.DoesNotContain(" at ", body);
        }

        [Fact]
        public async Task Live_runs_no_dependency_checks()
        {
            await using var app = await StartApp(failing: true);
            var response = await app.GetTestClient().GetAsync("/health/live");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("{\"status\":\"Healthy\",\"checks\":{}}", await response.Content.ReadAsStringAsync());
        }

        private static async Task<WebApplication> StartApp(bool failing)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddRouting();
            builder.Services.AddHealthChecks()
                .AddCheck(HealthEndpoints.Postgres, () => HealthCheckResult.Healthy())
                .AddCheck(HealthEndpoints.RabbitMq, () => failing
                    ? HealthCheckResult.Unhealthy("Not ready: rabbitmq://rabbitmq/StripeMessageReceiver", new InvalidOperationException(LeakyMessage))
                    : HealthCheckResult.Healthy())
                .AddCheck(HealthEndpoints.R2, () => HealthCheckResult.Healthy());
            var app = builder.Build();
            app.MapMyHubHealthChecks();
            await app.StartAsync();
            return app;
        }

        // ---- Timeouts and the R2 probe ----

        [Fact]
        public async Task A_hung_dependency_fails_fast_instead_of_hanging_the_probe()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IStorageHealthProbe>(new HangingProbe());
            services.AddMyHubHealthChecks();
            await using var provider = services.BuildServiceProvider();

            var sw = Stopwatch.StartNew();
            var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(r => r.Name == HealthEndpoints.R2);
            sw.Stop();

            Assert.Equal(HealthStatus.Unhealthy, report.Entries[HealthEndpoints.R2].Status);
            Assert.True(sw.Elapsed < HealthEndpoints.CheckTimeout + TimeSpan.FromSeconds(2), $"probe took {sw.Elapsed}");
        }

        [Fact]
        public async Task R2_success_is_cached_briefly_and_failure_is_never_cached()
        {
            var probe = new CountingProbe();
            var clock = new ManualClock();
            var check = new R2HealthCheck(probe, clock);

            await check.CheckHealthAsync(new HealthCheckContext());
            await check.CheckHealthAsync(new HealthCheckContext());
            Assert.Equal(1, probe.Calls); // second poll within the window: no R2 call

            clock.Advance(R2HealthCheck.SuccessCacheDuration);
            probe.Fail = true;
            await Assert.ThrowsAnyAsync<Exception>(() => check.CheckHealthAsync(new HealthCheckContext()));
            await Assert.ThrowsAnyAsync<Exception>(() => check.CheckHealthAsync(new HealthCheckContext()));
            Assert.Equal(3, probe.Calls); // failures always re-probe

            probe.Fail = false;
            var result = await check.CheckHealthAsync(new HealthCheckContext());
            Assert.Equal(HealthStatus.Healthy, result.Status);
            Assert.Equal(4, probe.Calls);
        }

        private sealed class HangingProbe : IStorageHealthProbe
        {
            // Ignores the token on purpose: the check must still return when the timeout fires.
            public Task ProbeAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite);
        }

        private sealed class CountingProbe : IStorageHealthProbe
        {
            public int Calls;
            public bool Fail;

            public Task ProbeAsync(CancellationToken ct)
            {
                Calls++;
                return Fail ? Task.FromException(new InvalidOperationException("r2 down")) : Task.CompletedTask;
            }
        }

        private sealed class ManualClock : TimeProvider
        {
            private DateTimeOffset _now = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => _now;
            public void Advance(TimeSpan by) => _now += by;
        }
    }

    // A real MassTransit bus that keeps redialling an absent broker for seconds. Run alone (after the parallel
    // batch) so its reconnect loop cannot starve timing-sensitive harness tests elsewhere in the suite.
    [CollectionDefinition(Name, DisableParallelization = true)]
    public class RabbitMqBusHealthCollection
    {
        public const string Name = "RabbitMQ bus health (serial)";
    }

    [Collection(RabbitMqBusHealthCollection.Name)]
    public class RabbitMqHealthCheckTests
    {
        // ---- RabbitMQ: the real MassTransit wiring, against a broker that is not there ----

        [Fact]
        public async Task Rabbitmq_check_is_unhealthy_when_the_broker_is_unreachable()
        {
            // Nothing listens on 127.0.0.1:5672 on the test host — the same state as a stopped broker container.
            // Watch the whole window (never stop early), so a check that goes green once the bus "starts" and
            // retries in the background — the silent-consumer failure — would be caught here.
            var observed = await RunBusAndCheck(isTesting: false, TimeSpan.FromSeconds(5), stopOnHealthy: false);

            Assert.NotEmpty(observed);
            Assert.DoesNotContain(HealthStatus.Healthy, observed);
        }

        [Fact]
        public async Task Rabbitmq_check_is_healthy_when_the_bus_is_connected()
        {
            // Control for the test above: same registration, a transport that does connect (in-memory).
            var observed = await RunBusAndCheck(isTesting: true, TimeSpan.FromSeconds(20), stopOnHealthy: true);

            Assert.Equal(HealthStatus.Healthy, observed.Last());
        }

        private static async Task<List<HealthStatus>> RunBusAndCheck(bool isTesting, TimeSpan window, bool stopOnHealthy)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [RabbitMqConnectionSettings.HostKey] = "127.0.0.1",
                [RabbitMqConnectionSettings.UsernameKey] = "guest",
                [RabbitMqConnectionSettings.PasswordKey] = "guest",
            }).Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddMyHubMessaging(configuration, isTesting, isProduction: false);
            await using var provider = services.BuildServiceProvider();

            var hosted = provider.GetServices<IHostedService>().ToList();
            foreach (var h in hosted) await h.StartAsync(CancellationToken.None);
            try
            {
                var health = provider.GetRequiredService<HealthCheckService>();
                var observed = new List<HealthStatus>();
                var sw = Stopwatch.StartNew();
                do
                {
                    var report = await health.CheckHealthAsync(r => r.Name == HealthEndpoints.RabbitMq);
                    Assert.True(report.Entries.ContainsKey(HealthEndpoints.RabbitMq), "MassTransit bus check is not registered as 'rabbitmq'");
                    observed.Add(report.Entries[HealthEndpoints.RabbitMq].Status);
                    if (stopOnHealthy && observed[^1] == HealthStatus.Healthy) break;
                    await Task.Delay(250);
                } while (sw.Elapsed < window);
                return observed;
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                foreach (var h in hosted) await h.StopAsync(stop.Token);
            }
        }
    }
}
