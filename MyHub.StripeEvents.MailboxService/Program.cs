using MyHub.StripeEvents.DTOs;
using MyHub.StripeEvents.MailboxService.Controllers;
using MyHub.Hosting;
using MassTransit;
using Serilog;
using Serilog.Events;
using System.Threading.RateLimiting;

namespace MyHub.StripeEvents.MailboxService
{
    public class Program
    {
        /// <summary>
        /// Per source IP. Stripe sends from a small set of addresses, and one account's normal webhook rate is
        /// far below this; a scanner hammering the route is not.
        /// </summary>
        public const int WebhookPermitsPerMinute = 120;

        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Host.UseSerilog((hostingContext, loggerConfiguration) =>
            {
                var env = hostingContext.HostingEnvironment;

                loggerConfiguration
                    .ReadFrom.Configuration(hostingContext.Configuration)
                    .Enrich.FromLogContext()
                    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                    .MinimumLevel.Override("System", LogEventLevel.Warning)
                    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Information)
                    .MinimumLevel.Override("Microsoft.AspNetCore.Authentication", LogEventLevel.Verbose);

                if (env.IsDevelopment())
                {
                    loggerConfiguration
                        .WriteTo.Console(outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                        .WriteTo.File(new Serilog.Formatting.Display.MessageTemplateTextFormatter("{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}", null),
                                      "logs/log-.txt",
                                      rollingInterval: RollingInterval.Day,
                                      retainedFileCountLimit: 7,
                                      restrictedToMinimumLevel: LogEventLevel.Information);
                }
                else
                {
                    // Azure Application Insights fully removed; production logs go to the console
                    // (collected by the container runtime).
                    loggerConfiguration
                                .WriteTo.Console(outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}", restrictedToMinimumLevel: LogEventLevel.Warning);
                }
            });
            // Add services to the container.

            builder.Services.AddControllers();
            // Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen();

            // Transport: Azure Service Bus -> RabbitMQ via MassTransit. Mailbox only publishes.
            // Fail fast: in Production a missing/blank RabbitMQ key makes the mailbox refuse to start
            // (see RabbitMqConnectionSettings). Values are never logged.
            var rabbitMq = RabbitMqConnectionSettings.Read(key => builder.Configuration[key], builder.Environment.IsProduction());
            builder.Services.AddMassTransit(x =>
            {
                x.UsingRabbitMq((context, cfg) =>
                {
                    cfg.Host(rabbitMq.Host, "/", h =>
                    {
                        h.Username(rabbitMq.Username);
                        h.Password(rabbitMq.Password);
                    });
                    cfg.ConfigureEndpoints(context);
                });
            });

            // KAN-172: edge verification. Fail closed on a missing secret (503 per request, see MailboxController)
            // rather than refusing to start — a content-only instance has no Stripe key at all.
            var webhookSecret = StripeWebhookSecret.Read(key => builder.Configuration[key], builder.Environment.IsProduction());
            builder.Services.AddSingleton(webhookSecret);
            builder.Services.AddSingleton(TimeProvider.System);

            // Behind Traefik: take the client IP from X-Forwarded-For so the rate-limit partition and the
            // rejection log see the caller, not the proxy. KAN-183: same trust as the API, via the shared helper —
            // only peers in ForwardedHeaders:KnownNetworks/KnownProxies (default RFC1918) may set the headers.
            builder.Services.AddTrustedForwardedHeaders(builder.Configuration);

            // In-box rate limiter on POST / — per source IP, fixed window, no queue. Stripe treats a 429 as a
            // failed delivery and retries with backoff, so a genuine burst is delayed, never lost.
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.AddPolicy(MailboxController.RateLimitPolicy, httpContext =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = WebhookPermitsPerMinute,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        }));
            });

            var app = builder.Build();

            if (!webhookSecret.IsConfigured)
                app.Logger.LogWarning("Stripe webhook signing secret '{KeyName}' is not configured: every webhook will be refused with 503 until it is set.", webhookSecret.KeyName);

            app.UseForwardedHeaders();

            // Configure the HTTP request pipeline.
            if (app.Environment.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI();
            }

            // KAN-183: no UseHttpsRedirection. TLS terminates at Traefik (whose web entrypoint already redirects
            // to https) and the container listens on plain http://+:8080, so an in-app redirect could only ever
            // fire for a request that did not come through Traefik.

            app.UseAuthorization();

            app.UseRateLimiter();

            app.MapControllers();

            app.Run();
        }
    }
}