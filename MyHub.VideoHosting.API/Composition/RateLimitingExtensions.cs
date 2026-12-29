using System.Net;
using System.Threading.RateLimiting;
using MyHub.VideoHosting.API.Auth.AccountApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.API.Composition
{
    /// <summary>
    /// KAN-182: the in-box ASP.NET Core rate limiter for the anonymous OAuth/IdP surface (and POST /Error).
    /// <para>
    /// One named fixed-window policy per endpoint group, partitioned by client IP. The client IP is
    /// <c>HttpContext.Connection.RemoteIpAddress</c> AFTER <c>UseForwardedHeaders()</c>, i.e. the address KAN-183's
    /// trusted-proxy config produces: the X-Forwarded-For hop when the peer is a trusted proxy (Traefik), the
    /// socket peer otherwise — so a client cannot pick its own bucket by spoofing X-Forwarded-For.
    /// </para>
    /// <para>
    /// Limits come from configuration, section <c>RateLimiting:&lt;Policy&gt;</c> with keys <c>PermitLimit</c> and
    /// <c>WindowSeconds</c> (env: <c>RateLimiting__AuthToken__PermitLimit</c>, ...). Policies: <c>AuthToken</c>,
    /// <c>AuthAuthorize</c>, <c>ErrorLog</c>, <c>FilmView</c>, <c>PageInquiry</c>, the <c>Account*</c> /account policies
    /// (KAN-233); unset keys fall back to the defaults below.
    /// </para>
    /// <para>
    /// A rejection is a 429 <c>application/problem+json</c> with a <c>Retry-After</c> header (whole seconds); under
    /// <c>/account</c> the body also carries <c>code: "rate_limited"</c>.
    /// </para>
    /// <para>
    /// Known limitation: every bucket lives in process memory — per process, reset by a restart. Acceptable with one
    /// API process per instance; a shared (Redis) store is only needed if the API is scaled horizontally.
    /// </para>
    /// </summary>
    public static class RateLimitingExtensions
    {
        public const string SectionName = "RateLimiting";

        /// <summary>POST /Auth/token. Partitioned by client IP + client_id (see <see cref="TokenPartitionKey"/>).</summary>
        public const string AuthToken = "AuthToken";
        /// <summary>GET /Auth/authorize. Partitioned by client IP.</summary>
        public const string AuthAuthorize = "AuthAuthorize";
        /// <summary>POST /Error (already admin-only since KAN-150; limited as defense in depth). Client IP.</summary>
        public const string ErrorLog = "ErrorLog";
        /// <summary>
        /// POST /Films/{id}/view (KAN-159, anonymous allowed). Client IP. The limiter runs before authentication, so
        /// the signed-in user id is not known here, and the anonymous viewer key mixes in the User-Agent, which the
        /// caller controls; the IP is the partition a client cannot pick for itself. Dedup (one view per viewer per
        /// video per 24 h) is the real inflation guard; this only bounds the write rate.
        /// </summary>
        public const string FilmView = "FilmView";
        /// <summary>POST /pages/{slug}/inquiries. Client IP, kept in memory only. Each accepted one mails the owner.</summary>
        public const string PageInquiry = "PageInquiry";
        /// <summary>
        /// PUT /me/progress/{videoId} (KAN-162). Partitioned by the AUTHENTICATED user id, so it is NOT an endpoint
        /// policy of the middleware (which runs before authentication): the controller enforces it after JwtBearer
        /// through <see cref="PerUserRateLimiter"/>, with the same limits config and the same 429 body.
        /// </summary>
        public const string WatchProgress = "WatchProgress";

        // ---- KAN-233 (RR-API-12): the /account JSON API (design razor-removal §2.2, "Rate limit" column). ----
        // Per-IP endpoint policies, attached as [EnableRateLimiting(...)] on the /account actions (RR-API-13..17).
        // They limit every method of the endpoint they are attached to.

        /// <summary>POST /account/login. Client IP.</summary>
        public const string AccountLogin = "AccountLogin";
        /// <summary>POST /account/login/2fa and /account/login/recovery. Client IP.</summary>
        public const string Account2fa = "Account2fa";
        /// <summary>POST /account/register. Client IP.</summary>
        public const string AccountRegister = "AccountRegister";
        /// <summary>POST /account/forgot-password and /account/resend-confirmation (endpoints that send mail). Client IP.</summary>
        public const string AccountEmail = "AccountEmail";
        /// <summary>POST /account/reset-password. Client IP.</summary>
        public const string AccountReset = "AccountReset";
        /// <summary>POST /account/confirm-email and /account/confirm-email-change. Client IP.</summary>
        public const string AccountConfirm = "AccountConfirm";
        /// <summary>GET /account/session. Client IP.</summary>
        public const string AccountSession = "AccountSession";
        /// <summary>POST /account/logout (KAN-235). Client IP.</summary>
        public const string AccountLogout = "AccountLogout";

        // Per-account-key limits. NOT middleware policies: the key (the submitted email, the partial-auth or the
        // signed-in user id) is only known inside the handler (partition functions are synchronous and cannot read
        // a JSON body), so handlers acquire them through AccountKeyRateLimiter after binding the request.

        /// <summary>
        /// /account/manage/* password-checking endpoints, per AUTHENTICATED user id
        /// (<see cref="AccountKeyRateLimiter.TryAcquireForUser"/>).
        /// </summary>
        public const string AccountManage = "AccountManage";
        /// <summary>POST /account/login, per normalized submitted email (<see cref="AccountKeyRateLimiter.TryAcquireForEmail"/>).</summary>
        public const string AccountLoginPerEmail = "AccountLoginPerEmail";
        /// <summary>POST /account/register, per normalized submitted email.</summary>
        public const string AccountRegisterPerEmail = "AccountRegisterPerEmail";
        /// <summary>POST /account/forgot-password and /account/resend-confirmation (one shared bucket), per normalized submitted email.</summary>
        public const string AccountEmailPerEmail = "AccountEmailPerEmail";
        /// <summary>POST /account/login/2fa and /account/login/recovery, per partial-auth user id (<c>Identity.TwoFactorUserId</c>).</summary>
        public const string Account2faPerUser = "Account2faPerUser";

        /// <summary>The /account policies the middleware partitions by client IP (every method limited).</summary>
        public static readonly IReadOnlyList<string> AccountIpPolicies = new[]
        {
            AccountLogin, Account2fa, AccountRegister, AccountEmail, AccountReset, AccountConfirm, AccountSession, AccountLogout,
        };

        public const string ProblemType = "https://tools.ietf.org/html/rfc6585#section-4";
        public const string ProblemTitle = "Too many requests.";

        // client_id is attacker-controlled; bounding it bounds the per-partition key size.
        private const int MaxClientIdKeyLength = 64;
        // The token form is a handful of short fields; a larger body is not read before the limiter.
        private const long MaxTokenFormBytesToPeek = 16 * 1024;

        public static readonly IReadOnlyDictionary<string, RateLimitPolicySettings> Defaults =
            new Dictionary<string, RateLimitPolicySettings>
            {
                [AuthToken] = new(PermitLimit: 30, WindowSeconds: 60),
                [AuthAuthorize] = new(PermitLimit: 30, WindowSeconds: 60),
                [ErrorLog] = new(PermitLimit: 30, WindowSeconds: 60),
                // One request per video started; generous so viewers sharing a NAT/CGNAT address are not starved.
                [FilmView] = new(PermitLimit: 60, WindowSeconds: 60),
                // Refused submissions count too, so this leaves room for correcting a few typos.
                [PageInquiry] = new(PermitLimit: 10, WindowSeconds: 600),
                // The player saves every ~15 s plus on pause/seek/end (~4-8/min per tab); 30/min leaves room for a
                // few tabs and seek bursts while bounding writes per account.
                [WatchProgress] = new(PermitLimit: 30, WindowSeconds: 60),

                // KAN-233: /account per-IP policies.
                [AccountLogin] = new(PermitLimit: 10, WindowSeconds: 60),
                [Account2fa] = new(PermitLimit: 10, WindowSeconds: 60),
                [AccountRegister] = new(PermitLimit: 5, WindowSeconds: 600),
                [AccountEmail] = new(PermitLimit: 5, WindowSeconds: 600),
                [AccountReset] = new(PermitLimit: 10, WindowSeconds: 600),
                [AccountConfirm] = new(PermitLimit: 20, WindowSeconds: 600),
                [AccountSession] = new(PermitLimit: 60, WindowSeconds: 60),
                [AccountLogout] = new(PermitLimit: 30, WindowSeconds: 60),
                // KAN-233: /account per-account-key limits (AccountKeyRateLimiter).
                [AccountManage] = new(PermitLimit: 10, WindowSeconds: 600),
                [AccountLoginPerEmail] = new(PermitLimit: 10, WindowSeconds: 900),
                [AccountRegisterPerEmail] = new(PermitLimit: 3, WindowSeconds: 3600),
                [AccountEmailPerEmail] = new(PermitLimit: 3, WindowSeconds: 3600),
                [Account2faPerUser] = new(PermitLimit: 5, WindowSeconds: 300),
            };

        /// <summary>
        /// Reads every policy's limits (config over <see cref="Defaults"/>). Called at startup so a non-positive
        /// value stops the container instead of silently disabling or breaking a limiter.
        /// </summary>
        public static RateLimitSettings ReadSettings(IConfiguration configuration)
        {
            var policies = new Dictionary<string, RateLimitPolicySettings>();
            foreach (var (name, fallback) in Defaults)
            {
                var section = configuration.GetSection($"{SectionName}:{name}");
                var permitLimit = section.GetValue("PermitLimit", fallback.PermitLimit);
                var windowSeconds = section.GetValue("WindowSeconds", fallback.WindowSeconds);
                if (permitLimit <= 0)
                    throw new InvalidOperationException($"'{SectionName}:{name}:PermitLimit' must be a positive integer (was {permitLimit}).");
                if (windowSeconds <= 0)
                    throw new InvalidOperationException($"'{SectionName}:{name}:WindowSeconds' must be a positive integer (was {windowSeconds}).");
                policies[name] = new RateLimitPolicySettings(permitLimit, windowSeconds);
            }
            return new RateLimitSettings(policies);
        }

        public static IServiceCollection AddMyHubRateLimiting(this IServiceCollection services, IConfiguration configuration)
        {
            var settings = ReadSettings(configuration);
            services.AddSingleton(settings);
            services.AddSingleton<PerUserRateLimiter>();
            services.AddSingleton<AccountKeyRateLimiter>();

            services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.OnRejected = WriteRejectionAsync;

                foreach (var policy in AccountIpPolicies)
                    options.AddPolicy(policy, ctx => FixedWindow(ClientIp(ctx), settings[policy]));

                options.AddPolicy(AuthToken, ctx =>
                    FixedWindow(TokenPartitionKey(ctx), settings[AuthToken]));

                options.AddPolicy(AuthAuthorize, ctx =>
                    FixedWindow(ClientIp(ctx), settings[AuthAuthorize]));

                options.AddPolicy(ErrorLog, ctx =>
                    FixedWindow(ClientIp(ctx), settings[ErrorLog]));

                options.AddPolicy(FilmView, ctx =>
                    FixedWindow(ClientIp(ctx), settings[FilmView]));

                options.AddPolicy(PageInquiry, ctx =>
                    FixedWindow(ClientIp(ctx), settings[PageInquiry]));
            });
            return services;
        }

        /// <summary>
        /// Adds the limiter to the pipeline. Must run after <c>UseForwardedHeaders()</c> (client IP) and after
        /// routing (endpoint policies are read from endpoint metadata).
        /// </summary>
        public static IApplicationBuilder UseMyHubRateLimiting(this IApplicationBuilder app)
        {
            // The AuthToken partition needs client_id, which is a form field. Partition functions are synchronous,
            // so buffer the (small) form here, asynchronously; model binding then reuses the parsed form.
            app.Use(async (ctx, next) =>
            {
                if (IsPolicy(ctx, AuthToken)
                    && ctx.Request.HasFormContentType
                    && ctx.Request.ContentLength is > 0 and <= MaxTokenFormBytesToPeek)
                {
                    try { await ctx.Request.ReadFormAsync(ctx.RequestAborted); }
                    catch (InvalidDataException) { /* malformed form: partition by IP only; the endpoint rejects it */ }
                }
                await next(ctx);
            });
            app.UseRateLimiter();
            return app;
        }

        /// <summary>
        /// The client IP as the app sees it after forwarded-headers processing; IPv4-mapped IPv6 is unmapped so
        /// one client never splits across two buckets.
        /// </summary>
        public static string ClientIp(HttpContext ctx)
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip is null) return "unknown";
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return ip.ToString();
        }

        /// <summary>
        /// "{client IP}|{client_id}". client_id only SUBDIVIDES the per-IP budget; it is never a bucket shared
        /// across IPs, because client_id is public (it ships in the SPA bundle) and a cross-IP client_id bucket
        /// would let anyone lock every user of that client out of /Auth/token. Varying client_id buys an attacker
        /// nothing: an unknown client_id is rejected by the endpoint (invalid_client), and codes/refresh tokens
        /// are bound to their client.
        /// </summary>
        public static string TokenPartitionKey(HttpContext ctx)
        {
            var clientId = string.Empty;
            if (ctx.Request.HasFormContentType && ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IFormFeature>()?.Form is { } form)
            {
                clientId = form["client_id"].ToString().Trim().ToLowerInvariant();
                if (clientId.Length > MaxClientIdKeyLength) clientId = clientId[..MaxClientIdKeyLength];
            }
            return $"{ClientIp(ctx)}|{clientId}";
        }

        private static bool IsPolicy(HttpContext ctx, string policy) =>
            string.Equals(ctx.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName, policy, StringComparison.Ordinal);

        private static RateLimitPartition<string> FixedWindow(string key, RateLimitPolicySettings limits) =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limits.PermitLimit,
                Window = TimeSpan.FromSeconds(limits.WindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true,
            });

        private static ValueTask WriteRejectionAsync(OnRejectedContext context, CancellationToken cancellationToken)
        {
            int? seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
                : null;
            return WriteTooManyRequestsAsync(context.HttpContext, seconds, cancellationToken);
        }

        /// <summary>
        /// The 429 response every limit answers with (middleware policies and <see cref="PerUserRateLimiter"/>):
        /// <c>application/problem+json</c>, <c>Cache-Control: no-store</c>, and <c>Retry-After</c> when known.
        /// </summary>
        public static async ValueTask WriteTooManyRequestsAsync(HttpContext http, int? retryAfterSeconds, CancellationToken cancellationToken)
        {
            var problem = new ProblemDetails
            {
                Type = ProblemType,
                Title = ProblemTitle,
                Status = StatusCodes.Status429TooManyRequests,
                Detail = "The request limit for this endpoint has been reached. Retry after the interval in the Retry-After header.",
            };
            problem.Extensions["traceId"] = ExceptionHandlingExtensions.TraceIdFor(http);
            // KAN-233: /account problems always carry a stable `code` (RR-API-11 contract, design §2.2).
            if (AccountProblems.IsAccountPath(http.Request))
                problem.Extensions[AccountProblems.CodeKey] = AccountErrorCodes.RateLimited;

            if (retryAfterSeconds is { } seconds)
            {
                http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                problem.Extensions["retryAfter"] = seconds;
            }

            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            http.Response.Headers.CacheControl = "no-store";
            await http.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken);
        }
    }

    public sealed record RateLimitPolicySettings(int PermitLimit, int WindowSeconds);

    /// <summary>The effective limits per policy, as read at startup (registered as a singleton).</summary>
    public sealed class RateLimitSettings
    {
        private readonly IReadOnlyDictionary<string, RateLimitPolicySettings> _policies;
        public RateLimitSettings(IReadOnlyDictionary<string, RateLimitPolicySettings> policies) => _policies = policies;
        public RateLimitPolicySettings this[string policy] => _policies[policy];
    }
}
