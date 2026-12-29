using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MyHub.VideoHosting.API.Health
{
    /// <summary>
    /// Unauthenticated health endpoints for Traefik, Docker and the external monitor.
    /// <list type="bullet">
    ///   <item><c>/health/live</c> — the process is up and serving requests. Runs NO dependency checks, so a
    ///   broker/DB outage never gets a healthy container restarted in a loop.</item>
    ///   <item><c>/health/ready</c> — every dependency answers: Postgres (a real query), RabbitMQ (the
    ///   MassTransit bus is connected and its receive endpoints are consuming) and R2 (HEAD bucket).</item>
    ///   <item><c>/health</c> — same checks as ready; the stable URL for the external monitor.</item>
    /// </list>
    /// 200 only when every check is Healthy; 503 otherwise (Degraded included — for the bus, "degraded"
    /// means an endpoint is not consuming, which is exactly the failure these checks exist to surface).
    /// The body is a compact per-dependency status: no descriptions, exceptions, hostnames or connection
    /// strings — the MassTransit check description carries broker URIs, so it is deliberately dropped.
    /// </summary>
    public static class HealthEndpoints
    {
        public const string Postgres = "postgres";
        public const string RabbitMq = "rabbitmq";
        public const string R2 = "r2";

        /// <summary>Per-check ceiling. Checks run concurrently, so this also bounds the whole probe.</summary>
        public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(3);

        public static IServiceCollection AddMyHubHealthChecks(this IServiceCollection services)
        {
            services.TryAddSingleton(TimeProvider.System);
            // Singleton so the R2 success cache survives between polls (AddCheck<T> would build a new one each run).
            services.AddSingleton<R2HealthCheck>();

            // The RabbitMQ check is registered by AddMassTransit itself (see MessagingServiceExtensions,
            // which names it "rabbitmq"). It reads the bus's live state — no extra broker connection per poll.
            services.AddHealthChecks()
                .AddCheck<PostgresHealthCheck>(Postgres, HealthStatus.Unhealthy, tags: null, timeout: CheckTimeout)
                .Add(new HealthCheckRegistration(R2, sp => sp.GetRequiredService<R2HealthCheck>(),
                    HealthStatus.Unhealthy, tags: null, timeout: CheckTimeout));
            return services;
        }

        public static IEndpointRouteBuilder MapMyHubHealthChecks(this IEndpointRouteBuilder endpoints)
        {
            var dependencies = Options(_ => true);
            endpoints.MapHealthChecks("/health", dependencies).AllowAnonymous();
            endpoints.MapHealthChecks("/health/ready", dependencies).AllowAnonymous();
            endpoints.MapHealthChecks("/health/live", Options(_ => false)).AllowAnonymous();
            return endpoints;
        }

        private static HealthCheckOptions Options(Func<HealthCheckRegistration, bool> predicate) => new()
        {
            Predicate = predicate,
            ResultStatusCodes =
            {
                [HealthStatus.Healthy] = StatusCodes.Status200OK,
                [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable,
                [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
            },
            ResponseWriter = WriteCompactResponse
        };

        /// <summary>
        /// <c>{"status":"Unhealthy","checks":{"postgres":"Healthy","rabbitmq":"Unhealthy","r2":"Healthy"}}</c>.
        /// Only check names and statuses are written — never Description, Exception or Data.
        /// </summary>
        public static Task WriteCompactResponse(HttpContext context, HealthReport report)
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            var body = new
            {
                status = report.Status.ToString(),
                checks = report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString())
            };
            return context.Response.WriteAsync(JsonSerializer.Serialize(body));
        }
    }
}
