using Microsoft.AspNetCore.Authorization;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Auth.AccountApi;

using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.AspNetCore.DataProtection;
using System.IO;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.Contracts.Repositories.OAuth;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using Serilog.Events;
using System.Configuration;
using System.Text;
using MyHub.VideoHosting.DAL.Config;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Domain.BackgroundWorkers.MyHub.VideoHosting.Domain.Services;
using MyHub.VideoHosting.Services.OAuth;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.Services.IdP;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.Services.Subscriptions;
using Microsoft.AspNetCore.Diagnostics;
using MyHub.Hosting;
using Hangfire;
using MassTransit;
using MyHub.VideoHosting.API.Attributes;
using MyHub.VideoHosting.Contracts.Services.About;
using MyHub.VideoHosting.Services.About;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Options;
using MyHub.VideoHosting.API.Utils;
using MyHub.VideoHosting.API.Utils.JsonStringLocalizer;
using Microsoft.Extensions.Localization;
using System.Globalization;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Infrastructure.ServiceCollectionExtension;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Infrastructure;
using MyHub.VideoHosting.Infrastructure;
using MyHub.VideoHosting.API.BackgroundJobs;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.API.Health;
using MyHub.VideoHosting.Contracts.Authorization;

namespace MyHub.VideoHosting.API
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Composition seam: a "Testing" environment (set by the integration-test WebApplicationFactory)
            // substitutes in-process test doubles for the four startup dial-outs — Postgres migrate,
            // RabbitMQ connect, Hangfire server, Stripe — so the real app can boot with no live infra.
            var isTesting = builder.Environment.IsEnvironment("Testing");

            // Work that runs outside the request pipeline — notably the Stripe bus consumer that
            // sends the invoice email — is never touched by UseRequestLocalization, so it would
            // otherwise resolve strings against the host OS culture (Polish on the current VPS).
            // Pin the UI culture only: CurrentCulture is deliberately left alone so number/date
            // formatting on the Polish VAT invoice PDF keeps its existing behaviour.
            CultureInfo.DefaultThreadCurrentUICulture = new CultureInfo("en-US");

            builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

            builder.Services.Configure<RequestLocalizationOptions>(options =>
            {
                // English is the default culture; Polish ("pl-PL") is selected by the culture cookie the SPA writes on its
                // own host (marketing pages routed here), else by Accept-Language, which the SPA sends with every API call.
                // The fluent calls must be applied to `options` itself: building a separate
                // RequestLocalizationOptions here would be discarded, leaving SupportedCultures at
                // its default (the host's own culture) and making the pl-PL cookie unsatisfiable.
                var supportedCultures = UiCultures.Supported;
                options.SetDefaultCulture(supportedCultures[0])
                    .AddSupportedCultures(supportedCultures)
                    .AddSupportedUICultures(supportedCultures);

                options.RequestCultureProviders = new List<IRequestCultureProvider>
                {
                    new CookieRequestCultureProvider(),
                    new AcceptLanguageUiCultureProvider { Options = options }
                };
            });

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
                    // Console is the only sink (captured by Docker/journald on the VPS).
                    loggerConfiguration
                                .WriteTo.Console(outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}", restrictedToMinimumLevel: LogEventLevel.Information);
                }
            });


            // Per-tenant CORS: the production allow-list comes from configuration (ClientUrl, set
            // per-deploy via the CLIENT_URL env var) instead of a hardcoded host, so each tenant
            // allows its own SPA origin. Supports a comma/semicolon-separated list for multi-origin
            // deploys. The stale Azure App Service origin (mytube.azurewebsites.net) is dropped.
            // RR-API-11: the same origin list feeds the CSRF origin check of the /account API. Headers and methods
            // are an allowlist (Content-Type, X-CSRF, Accept-Language; GET/POST/PUT/PATCH/DELETE), preflights are
            // cached 10 min, and Production refuses to start with an empty or non-https ClientUrl.
            var spaOrigins = SpaOrigins.Read(builder.Configuration, builder.Environment.IsDevelopment(), builder.Environment.IsProduction());
            builder.Services.AddMyHubCors(spaOrigins);
            // Single provider-neutral connection string across environments. In Development it
            // comes from appsettings.Development.json; in Production from the container env
            // (ConnectionStrings__DefaultConnection). Points at Postgres now (was SQL Server).
            var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

            builder.Services.AddHttpContextAccessor();

            // Behind TLS-terminating Traefik: honor X-Forwarded-Proto/For so the app knows it is
            // served over HTTPS (correct scheme for OAuth redirects, secure cookies, generated URLs).
            // KAN-183: only from trusted peers (ForwardedHeaders:KnownNetworks/KnownProxies, default RFC1918),
            // so a client cannot spoof its IP into the rate limiter or the anonymous view-key hash.
            builder.Services.AddTrustedForwardedHeaders(builder.Configuration);
            // KAN-182: per-client-IP rate limits on /Auth/token, /Auth/authorize, the /account API and
            // POST /Error. Limits in RateLimiting:<Policy>:{PermitLimit,WindowSeconds}; see RateLimitingExtensions.
            builder.Services.AddMyHubRateLimiting(builder.Configuration);

            var apiUrl = builder.Configuration.GetValue<string>("ApiUrl");
            var clientId = builder.Configuration.GetValue<string>("ClientId");
            // Fail fast: a missing or <32-byte signing key used to surface as a 500 on the first login
            // in production. Reading it through JwtSigningKey here — before any request is served —
            // makes the app refuse to start instead. The key value is never logged.
            var jwtSigningKey = JwtSigningKey.Create(builder.Configuration);
            // RR-API-10: account UI config (Auth:*). Validated here so a bad deploy refuses to boot (non-https or
            // non-CORS SpaBaseUrl, API/SPA not same-site per Auth:RegistrableDomain). KAN-250: the SPA is the only
            // account UI, so these keys are required on every instance.
            var authOptions = AuthOptions.Read(builder.Configuration, builder.Environment.IsDevelopment());
            builder.Services.AddSingleton(authOptions);
            var accountLinks = new AccountLinkBuilder(authOptions);
            builder.Services.AddSingleton<IAccountLinkBuilder>(accountLinks);
            // KAN-236 (RR-API-15): /account register/resend mails go out off the request path (no timing enumeration).
            builder.Services.AddSingleton<IAccountEmailDispatcher, BackgroundAccountEmailDispatcher>();
            // RR-API-20: the Stripe onboarding refresh_url is an SPA route too (Infrastructure sees only this contract).
            builder.Services.AddSingleton<IStripeOnboardingLinkTargets>(accountLinks);
            // RR-API-21: IProblemDetailsService for the status-code handling.
            builder.Services.AddMyHubStatusCodeHandling();
            var adminEmail = builder.Configuration.GetValue<string>("AdminEmail");
            // Per-deploy admin seed password, no default. A set-but-short value fails fast in Production;
            // a MISSING value is decided by AdminSeeder (fails Production only when no admin exists yet,
            // generates a random one elsewhere). Seeding is create-if-missing, see AdminPassword.
            // The value is never logged.
            var adminPassword = AdminPassword.Read(builder.Configuration, builder.Environment.IsProduction());

            builder.Services.AddDataAccessLayer(connectionString);

            // Persist Data Protection keys to a MOUNTED volume (compose: dataprotection_keys -> /keys) with
            // a STABLE application name. Without this, keys live in the ephemeral container FS and every
            // deploy rotates them, invalidating all Identity.Application cookie sessions (logged-out users,
            // uploads 400 with "Unprotect ticket failed"). The DirectoryInfo is created if missing; in local
            // dev the /keys path may not exist, so fall back to the default key location there.
            var dpKeysDir = new DirectoryInfo("/keys");
            var dataProtection = builder.Services.AddDataProtection().SetApplicationName("MyHub");
            try
            {
                if (!dpKeysDir.Exists) dpKeysDir.Create();
                dataProtection.PersistKeysToFileSystem(dpKeysDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[startup] Data Protection: /keys not usable ({ex.Message}); using the default key location (non-persistent).");
            }

            // Multipart upload ceiling (stopgap so the admin can populate the library). Kestrel's
            // per-request limit is already disabled per-endpoint via [DisableRequestSizeLimit]; Traefik
            // imposes nothing and api.myhub.com.pl is DNS-only (no Cloudflare 100 MB cap). This lifts
            // ASP.NET's default 128 MB MultipartBodyLengthLimit to 2 GB. Tradeoff: the API stays in the
            // data path — the whole file spools to /tmp with a long blocking request. Presigned
            // direct-to-R2 (backlog) is the real fix for large files.
            builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
            {
                o.MultipartBodyLengthLimit = 2L * 1024 * 1024 * 1024; // 2 GB
            });

            // Cap transcode concurrency. The default (~20 workers) would start every queued upload at
            // once — 15 concurrent 4K ffmpeg ladders would OOM this 4-core/15 GB box. WorkerCount=2 lets
            // a batch of uploads QUEUE and process 2 at a time. Transcode (VideoProcessingJob) is the only
            // Hangfire job; the thumbnail backfill + token cleanup are separate hosted services, so this
            // cap doesn't starve them.
            // The Hangfire SERVER (background worker) is a startup dial-out: it polls Postgres storage and
            // runs jobs. Skipped under Testing — jobs are asserted as ENQUEUED against storage, never run.
            if (!isTesting)
                builder.Services.AddHangfireServer(options => options.WorkerCount = 2);

            builder.Services.AddSingleton<IJWTGenerator, JwtGenerator>();
            builder.Services.AddSingleton(sp => JobStorage.Current.GetMonitoringApi());
            builder.Services.AddSingleton<IStringLocalizerFactory, JsonStringLocalizerFactory>();

            builder.Services.AddScoped<IContentAccessResolver, ContentAccessResolver>();
            builder.Services.AddScoped<IInvoiceService, Infrastructure.InvoiceService>();
            builder.Services.AddScoped<IMerchantService, MerchantService>();
            builder.Services.AddScoped<IAddressService, AddressService>();
            builder.Services.AddScoped<IStripeProductsService, StripeProductsService>();
            builder.Services.AddScoped<IFilmService, FilmService>();
            builder.Services.AddScoped<IFeaturedService, FeaturedService>();
            builder.Services.AddScoped<IAboutPromoService, AboutPromoService>();
            builder.Services.AddScoped<IPromoEligibility, PromoEligibility>();
            builder.Services.AddScoped<IAccessService, AccessService>();
            builder.Services.AddScoped<ICollectionService, CollectionService>();
            builder.Services.AddScoped<IDeoVRService, DeoVRService>();
            // MyHubSettings singleton owner. Scoped (per-request DbContext) over a process-wide IMemoryCache,
            // so Get is cached across requests and Update invalidates it at runtime (no restart).
            builder.Services.AddMemoryCache();
            builder.Services.AddScoped<ISettingsService, SettingsService>();
            // Section Engine (L1): the sole published-page reader (mirrors ISettingsService — cache +
            // invalidate) and the out-of-band Razor renderer for the public marketing route.
            builder.Services.AddScoped<IPageService, PageService>();
            builder.Services.AddScoped<MyHub.VideoHosting.Contracts.Repositories.IPageInquiryRepository,
                MyHub.VideoHosting.DAL.Repositories.PageInquiryRepository>();
            builder.Services.AddScoped<MyHub.VideoHosting.API.Helpers.ISectionRenderer,
                MyHub.VideoHosting.API.Helpers.SectionRenderer>();
            // KAN-136: the entry-notice overlay — one renderer for GET /entry-notice/fragment and the SSR layout.
            builder.Services.AddScoped<MyHub.VideoHosting.API.Helpers.IEntryNoticeRenderer,
                MyHub.VideoHosting.API.Helpers.EntryNoticeRenderer>();
            // Section Engine (L2): resolve marketing CTAs to concrete, ABSOLUTE targets (the SSR page is
            // served from the API host, so Subscribe/Register must be absolute or they'd 404). Built once
            // from config: Register -> IAccountLinkBuilder.Register() ({SpaBaseUrl}/account/register),
            // Subscribe -> {ClientUrl}/subscribe (degrades to Register when PaymentMode=None). ClientUrl may be a comma/semicolon origin list
            // (CORS) — take the first as the SPA base.
            var ctaClientBase = (builder.Configuration.GetValue<string>("ClientUrl") ?? string.Empty)
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? string.Empty;
            if (!Enum.TryParse<MyHub.VideoHosting.Contracts.Payments.PaymentMode>(
                    builder.Configuration["PaymentMode"], ignoreCase: true, out var ctaPaymentMode))
                ctaPaymentMode = MyHub.VideoHosting.Contracts.Payments.PaymentMode.None;
            builder.Services.AddSingleton<MyHub.VideoHosting.API.Marketing.ICtaLinkResolver>(
                new MyHub.VideoHosting.API.Marketing.CtaLinkResolver(
                    accountLinks, ctaClientBase, ctaPaymentMode));
            // Disposable/temporary inbox domains (KAN-90), consulted by the registration page. Read once,
            // here, from lists embedded in MyHub.VideoHosting.Services.dll — deliberately NO
            // network on the boot path, so a github.com outage can never fail a deploy. A missing or empty
            // resource throws: that means a broken build output, and silently accepting every disposable
            // domain forever is a failure nobody would notice.
            builder.Services.AddSingleton(DisposableEmailDomainBlocklist.LoadEmbedded());
            builder.Services.AddScoped<IErrorLogsService, ErrorLogsService>();
            builder.Services.AddScoped<IUsersService, UsersService>();
            builder.Services.AddScoped<IConnectAccountsService, ConnectAccountsService>();
            builder.Services.AddScoped<IAuthorizationCodeService, AuthorizationCodeService>();
            builder.Services.AddScoped<IRefreshTokenService, RefreshTokenService>();
            builder.Services.AddScoped<IAccessTokenService, AccessTokenService>();
            builder.Services.AddScoped<IOAuthClientService, OAuthClientService>();
            builder.Services.AddScoped<IMyHubSignInManager, MyHubSignInManager>();
            builder.Services.AddScoped<IMyHubUserManager, MyHubUserManager>();
            // KAN-235 (RR-API-13): /account sign-in, lockout alerts (A3) and the one shared logout.
            builder.Services.AddScoped<IAccountSignInService, AccountSignInService>();
            builder.Services.AddScoped<AccountLockoutAlerts>();
            builder.Services.AddSingleton<LockoutAlertLedger>(_ => new LockoutAlertLedger());
            builder.Services.AddScoped<IAccountLogoutService, AccountLogoutService>();
            // KAN-237 (RR-API-16): reset + unlock + revoke every refresh-token family, as one operation.
            builder.Services.AddScoped<IAccountPasswordResetService, AccountPasswordResetService>();
            // KAN-238 (RR-API-14): the login_challenge (/auth/authorize -> SPA login -> next).
            builder.Services.AddScoped<ILoginChallengeService, LoginChallengeService>();
            // KAN-239 (RR-API-17): /account/manage/* (Identity side + step-up password) and the account delete.
            builder.Services.AddScoped<IAccountManageService, AccountManageService>();
            builder.Services.AddScoped<IAccountDeletionService, AccountDeletionService>();
            builder.Services.AddScoped<ISubscriptionPlanService, SubscriptionPlanService>();
            builder.Services.AddScoped<ICheckoutService, CheckoutService>();
            // Cooling-off withdrawal for one-time content purchases (POST /Users/OrderCancellation with
            // an entitlementId). Scoped — it sits on the per-request AppDbContext via IEntitlementRepository.
            builder.Services.AddScoped<IWithdrawalService,
                MyHub.VideoHosting.Infrastructure.Payments.WithdrawalService>();
            builder.Services.AddScoped<IAboutPageService, AboutPageService>();
            // Comments (forward-port). Thin service over ICommentRepository.
            builder.Services.AddScoped<ICommentService, CommentService>();
            // KAN-159 view counting. The anonymous-viewer salt secret is read once here: Production refuses to start
            // without Views:AnonymousKeySecret (named in the error, value never logged); elsewhere a random
            // per-process secret is used with a warning. Retention purge runs as a hosted service.
            var viewerKeys = MyHub.VideoHosting.Services.Views.ViewerKeyDeriver.FromConfiguration(
                builder.Configuration, builder.Environment.IsProduction());
            if (viewerKeys.IsEphemeral)
                Console.WriteLine($"[startup] WARNING: '{MyHub.VideoHosting.Services.Views.ViewerKeyDeriver.SecretConfigurationKey}' is not set; " +
                    "anonymous view keys use a random per-process salt secret (dedup resets on restart). Required in Production.");
            builder.Services.AddSingleton(viewerKeys);
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton(builder.Services, TimeProvider.System);
            builder.Services.AddScoped<IVideoViewService, MyHub.VideoHosting.Services.Views.VideoViewService>();
            builder.Services.AddHostedService<MyHub.VideoHosting.API.BackgroundJobs.VideoViewRetentionWorker>();
            // KAN-160 likes (registered users only; idempotent PUT/DELETE /Films/{id}/like).
            builder.Services.AddScoped<IVideoLikeService, MyHub.VideoHosting.Services.Likes.VideoLikeService>();
            // KAN-161 watchlist (registered users only; /me/watchlist, never output-cached).
            builder.Services.AddScoped<IWatchlistService, MyHub.VideoHosting.Services.Watchlist.WatchlistService>();
            // KAN-162 watch progress / continue watching (registered users only; /me/progress, never output-cached;
            // PUT limited per user by PerUserRateLimiter, registered with the rate limiter above).
            builder.Services.AddScoped<IWatchProgressService, MyHub.VideoHosting.Services.Progress.WatchProgressService>();
            // MyHub news. Owns the AUDIENCE rule for announcements (the one place it is decided), so it
            // needs live role + subscription/entitlement state — hence scoped, over the request DbContext.
            builder.Services.AddScoped<IAnnouncementService,
                MyHub.VideoHosting.Services.Announcements.AnnouncementService>();
            // BYO OpenAI key (deploy-per-customer): the client's own key, encrypted at rest in
            // InstanceSecrets and resolved ahead of the operator's OPENAI_API_KEY env var. Scoped —
            // the store sits on the per-request AppDbContext. Both OpenAI consumers below take the
            // resolver, so moderation and translation can never end up on different keys.
            builder.Services.AddScoped<IInstanceSecretStore,
                MyHub.VideoHosting.Services.Secrets.InstanceSecretStore>();
            builder.Services.AddScoped<IOpenAIKeyProvider,
                MyHub.VideoHosting.Services.Secrets.OpenAIKeyProvider>();
            // Reusable OpenAI translation seam (typed HttpClient) — also the future DB-i18n backbone.
            builder.Services.AddHttpClient<ITranslationService,
                MyHub.VideoHosting.Services.Translation.OpenAITranslationService>();
            // Content moderation (typed HttpClient); depends on ITranslationService (translate → moderate).
            builder.Services.AddHttpClient<IContentModerationService,
                MyHub.VideoHosting.Services.ContentModeration.OpenAIModerationService>();

            builder.Services.AddScoped<IStripeCustomerService, StripeCustomerService>();

            // Phase 3: video storage providers selected by the video-type declaration
            // (2D -> Cloudflare R2, implemented; VR -> Bunny stub seam). The resolver picks a
            // provider by VideoFormat, so a real Bunny VR provider is added later by registering
            // one more IVideoStorageProvider. R2 secrets come from user-secrets (Storage:R2:*).
            var r2Options = builder.Configuration.GetSection(R2Options.SectionName).Get<R2Options>() ?? new R2Options();
            // A blank AccountId is tolerated OUTSIDE Production (local dev: the provider skips the S3 client
            // and logs a Warning). In Production all video storage depends on it, so refuse to start with an
            // error naming the key rather than boot a deploy that cannot store or serve a single video.
            if (builder.Environment.IsProduction() && string.IsNullOrWhiteSpace(r2Options.AccountId))
                throw new InvalidOperationException(
                    $"Configuration '{R2VideoStorageProvider.AccountIdKey}' is blank. Production requires the Cloudflare R2 account id (and the other Storage:R2:* settings).");
            builder.Services.AddSingleton(r2Options);
            // Section Engine embeds: allowlisted iframe URL prefixes (appsettings "Pages:Embed"). Empty = embeds disabled.
            builder.Services.AddSingleton(
                builder.Configuration.GetSection(EmbedOptions.SectionName).Get<EmbedOptions>() ?? new EmbedOptions());
            // One R2 client instance serves both roles: storage provider and the /health bucket probe.
            builder.Services.AddSingleton<R2VideoStorageProvider>();
            builder.Services.AddSingleton<IVideoStorageProvider>(sp => sp.GetRequiredService<R2VideoStorageProvider>());
            builder.Services.AddSingleton<IStorageHealthProbe>(sp => sp.GetRequiredService<R2VideoStorageProvider>());
            builder.Services.AddSingleton<IVideoStorageProvider, VrVideoStorageProviderStub>();
            builder.Services.AddSingleton<IVideoStorageProviderResolver, VideoStorageProviderResolver>();

            // Phase 5: protected playback-URL providers. All content (2D and VR) is served from R2, so URL
            // issuance always resolves the R2/TwoD provider — the old throwing VR playback stub was removed
            // (dead code that had caused a 500 when resolved by format).
            builder.Services.AddSingleton<IPlaybackUrlProvider, R2PlaybackUrlProvider>();
            builder.Services.AddSingleton<IPlaybackUrlProviderResolver, PlaybackUrlProviderResolver>();

            // Phase 4: transcode pipeline (upload -> Hangfire job -> ffmpeg 2D HLS ladder -> R2).
            // Hard ceilings on the external media processes so a malformed upload cannot hang ffmpeg/ffprobe
            // forever and starve the 2-worker Hangfire pool. Overridable per environment: the flat env vars
            // TRANSCODE_FFPROBE_TIMEOUT_SECONDS / TRANSCODE_FFMPEG_TIMEOUT_MINUTES /
            // TRANSCODE_THUMBNAIL_TIMEOUT_SECONDS (as documented on the deploy side) win, with the nested
            // Transcode:* appsettings keys as the fallback. Poster extraction gets its own, much shorter
            // ceiling: it is a single-frame decode, so the encode's hours-long budget would only mean a
            // wedged thumbnail sits on a worker for two hours before the job publishes posterless anyway.
            var transcodeTimeouts = new TranscodeTimeoutOptions
            {
                FfprobeTimeoutSeconds = builder.Configuration.GetValue("TRANSCODE_FFPROBE_TIMEOUT_SECONDS",
                    builder.Configuration.GetValue("Transcode:FfprobeTimeoutSeconds", TranscodeTimeoutOptions.DefaultFfprobeTimeoutSeconds)),
                FfmpegTimeoutMinutes = builder.Configuration.GetValue("TRANSCODE_FFMPEG_TIMEOUT_MINUTES",
                    builder.Configuration.GetValue("Transcode:FfmpegTimeoutMinutes", TranscodeTimeoutOptions.DefaultFfmpegTimeoutMinutes)),
                ThumbnailTimeoutSeconds = builder.Configuration.GetValue("TRANSCODE_THUMBNAIL_TIMEOUT_SECONDS",
                    builder.Configuration.GetValue("Transcode:ThumbnailTimeoutSeconds", TranscodeTimeoutOptions.DefaultThumbnailTimeoutSeconds))
            };
            builder.Services.AddSingleton(transcodeTimeouts);

            // ffmpeg thread cap (TRANSCODE_FFMPEG_THREADS, then Transcode:FfmpegThreads). ffmpeg runs in
            // this container, so an uncapped ladder encode can take every core away from the API. Unset or
            // non-positive => ProcessorCount - 1, floored at 1. WorkerCount above is a separate dial.
            builder.Services.AddSingleton(ReadTranscodeThreadOptions(builder.Configuration));

            // Upload admission control (extension/MIME allowlist, per-file size cap, instance storage
            // quota), enforced at presign before any signed PUT URL is handed out. Same configuration
            // precedence as the transcode timeouts: the flat UPLOAD_* env vars win, the nested Upload:*
            // appsettings keys are the fallback, and the code defaults apply when neither is set.
            var uploadValidation = new UploadValidationOptions
            {
                AllowedExtensions = builder.Configuration.GetValue("UPLOAD_ALLOWED_EXTENSIONS",
                    builder.Configuration.GetValue("Upload:AllowedExtensions", UploadValidationOptions.DefaultAllowedExtensions))!,
                AllowedContentTypes = builder.Configuration.GetValue("UPLOAD_ALLOWED_CONTENT_TYPES",
                    builder.Configuration.GetValue("Upload:AllowedContentTypes", UploadValidationOptions.DefaultAllowedContentTypes))!,
                AllowedThumbnailExtensions = builder.Configuration.GetValue("UPLOAD_ALLOWED_THUMBNAIL_EXTENSIONS",
                    builder.Configuration.GetValue("Upload:AllowedThumbnailExtensions", UploadValidationOptions.DefaultAllowedThumbnailExtensions))!,
                AllowedThumbnailContentTypes = builder.Configuration.GetValue("UPLOAD_ALLOWED_THUMBNAIL_CONTENT_TYPES",
                    builder.Configuration.GetValue("Upload:AllowedThumbnailContentTypes", UploadValidationOptions.DefaultAllowedThumbnailContentTypes))!,
                MaxFileSizeBytes = builder.Configuration.GetValue("UPLOAD_MAX_FILE_SIZE_BYTES",
                    builder.Configuration.GetValue("Upload:MaxFileSizeBytes", UploadValidationOptions.DefaultMaxFileSizeBytes)),
                StorageQuotaBytes = builder.Configuration.GetValue("UPLOAD_STORAGE_QUOTA_BYTES",
                    builder.Configuration.GetValue("Upload:StorageQuotaBytes", UploadValidationOptions.DefaultStorageQuotaBytes))
            };
            builder.Services.AddSingleton(uploadValidation);
            // Scoped: the quota check reads the accepted-bytes total through the (scoped) repository.
            builder.Services.AddScoped<IUploadValidator, MyHub.VideoHosting.Services.Processing.UploadValidator>();
            builder.Services.AddSingleton<IProcessRunner, ProcessRunner>();
            builder.Services.AddSingleton<IHlsLadderTranscoder, MyHub.VideoHosting.Infrastructure.Video.HlsLadderTranscoder>();
            builder.Services.AddSingleton<IThumbnailGenerator, MyHub.VideoHosting.Infrastructure.Video.ThumbnailGenerator>();
            builder.Services.AddScoped<MyHub.VideoHosting.Services.Processing.ITranscodeFailureHandler,
                MyHub.VideoHosting.Services.Processing.TranscodeFailureHandler>();
            builder.Services.AddScoped<VideoProcessingJob>();
            // KAN-157 DurationSeconds backfill: registered for Hangfire, enqueued ONLY by the admin endpoint
            // POST /Processing/duration-backfill — deliberately not a hosted service (no run on startup).
            builder.Services.AddSingleton<IVideoDurationProbe, MyHub.VideoHosting.Infrastructure.Video.VideoDurationProbe>();
            builder.Services.AddScoped<VideoDurationBackfillJob>();
            builder.Services.AddHostedService<ProcessingRecoveryService>();
            // One-shot self-healing backfill of posters for legacy videos with no thumbnail (idempotent).
            builder.Services.AddHostedService<ThumbnailBackfillService>();

            builder.Services.AddTransient<IEmailService>(serviceProvider =>
            {
                int smtpPort;
                var logger = serviceProvider.GetRequiredService<ILogger<EmailService>>();
                var hasPortBeenParsed = int.TryParse(builder.Configuration.GetValue<string>("SMTPPort"), out smtpPort);
                var host = builder.Configuration.GetValue<string>("SMTPHost");
                var user = builder.Configuration.GetValue<string>("SMTPUser");
                var password = builder.Configuration.GetValue<string>("SMTPPassword");
                if (!hasPortBeenParsed || string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
                {
                    logger.LogError("One of the SMTP configuration is invalid or not set. Please ensure all of the SMTP config key value pairs have been populated and is SMTPPort a valid integer.");
                    throw new ConfigurationErrorsException("One of the SMTP configuration is invalid or not set. Please ensure all of the SMTP config key value pairs have been populated and is SMTPPort a valid integer.");
                }
                var razorViewEngine = serviceProvider.GetRequiredService<IRazorViewEngine>();
                var tempDataProvider = serviceProvider.GetRequiredService<ITempDataProvider>();
                return new EmailService(logger, host, smtpPort, user, password, razorViewEngine, tempDataProvider, serviceProvider);
            });
            // Key Vault is decommissioned; Stripe secrets are now sourced from local configuration.
            builder.Services.AddInfrastructureConfiguration(builder.Configuration);

            builder.Services.AddSingleton<IStripeOnboardingService, StripeOnboardingService>();
            
            builder.Services.AddHostedService<TokenCleanupWorker>();

            // Transport: Azure Service Bus -> RabbitMQ via MassTransit. This instance consumes
            // Stripe events published by the mailbox and filters by its own connect account id
            // (StripeMessageReceiver). Redistribution/billing logic itself is unchanged.
            // Transport: RabbitMQ in production, in-memory under Testing (see MessagingServiceExtensions).
            // Production refuses to start on a missing/blank RabbitMQ key (see RabbitMqConnectionSettings).
            builder.Services.AddMyHubMessaging(builder.Configuration, isTesting, builder.Environment.IsProduction());
            builder.Services.AddScoped<StripeEventReconciliationJob>();
            // /health, /health/ready, /health/live — Postgres, RabbitMQ (bus state) and R2 (see HealthEndpoints).
            builder.Services.AddMyHubHealthChecks();
            // Two intentional authorization schemes, kept in sync by /auth/isAuthenticated:
            //   1. JwtBearer (the "stac" access-token cookie) — the SPA's primary credential,
            //      obtained via the OAuth PKCE flow and refreshable via the "ltrt" cookie. Used by
            //      endpoints that declare [Authorize(AuthenticationSchemes = JwtBearerDefaults...)]
            //      (most admin/catalog/SAS endpoints).
            //   2. Identity application cookie (the DefaultAuthenticateScheme below) — a server
            //      session that /auth/isAuthenticated establishes (SignInManager.SignInAsync) AFTER
            //      it validates the stac JWT, so the cookie is always derived from a valid stac.
            //      Used by the remaining SPA endpoints and the /account API.
            // Every API [Authorize] now names its scheme explicitly (rather than relying on the
            // default below) so the two groups are visible and can't silently follow a default change.
            // NOTE for review: whether all SPA endpoints should standardize on the JwtBearer(stac)
            // scheme is an open decision — see deploy/OVERNIGHT-STATUS.md.
            builder.Services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = IdentityConstants.ApplicationScheme;
                options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
                options.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = apiUrl,
                    // Case-INSENSITIVE audience match (root cause #1): the JWT aud is the client id uppercased
                    // (JwtGenerator); comparing case-insensitively means the config ClientId case never matters.
                    // Same normalization as AuthController /auth/isAuthenticated and ClientStore.
                    AudienceValidator = (audiences, token, parameters) =>
                        audiences != null && audiences.Any(a => string.Equals(a, clientId, StringComparison.OrdinalIgnoreCase)),
                    IssuerSigningKey = jwtSigningKey
                }; // HACK: hardcoded values above prohibits usage of any other external IdPs 
                options.Events = new JwtBearerEvents();
                options.Events.OnMessageReceived = context =>
                {
                    if (context.Request.Cookies.ContainsKey("stac"))
                    {
                        context.Token = context.Request.Cookies["stac"];
                    }

                    return Task.CompletedTask;
                };
            });

            // The Identity application cookie challenges API (fetch/XHR) callers with a clean 401/403 they
            // can act on, instead of a redirect (which would defeat the SPA's 401-retry). Browser navigations
            // (Accept: text/html) redirect to the SPA: /login, /error?status=403 (RR-API-22).
            builder.Services.ConfigureApplicationCookie(options =>
            {
                CookieChallengeRedirects.Apply(options, authOptions, accountLinks);
                // KAN-235: host-only, HttpOnly, Secure, SameSite=Lax (design §2.3).
                IdentitySecuritySettings.ApplyCookie(options);
            });
            // KAN-235: explicit, configurable lockout (Auth:Lockout:*) + the partial-2FA / remember-browser cookies.
            IdentitySecuritySettings.Read(builder.Configuration).Register(builder.Services);
            // KAN-250: views remain only for out-of-band rendering — the email templates (Templates/, EmailService)
            // and the marketing pages (Marketing/, SectionRenderer), both precompiled into the assembly. Nothing
            // serves a .cshtml by route: no Razor Pages, no conventional routes.
            builder.Services.AddControllersWithViews()
                .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix);
            // RFC 9457 ProblemDetails; /account problems always carry a stable `code` (AccountProblems).
            builder.Services.AddMyHubProblemDetails();
            // One canonical admin authorization policy, named from the shared RoleNames — the same role
            // identity the token minting, /auth/isAuthenticated, and the Hangfire filter resolve through
            // RoleClaims. [Authorize(Policy = RoleNames.AdminPolicy)] can replace the scattered
            // [Authorize(Roles = "admin,ADMIN")] literals over time.
            builder.Services.AddAuthorization(options =>
                options.AddPolicy(RoleNames.AdminPolicy, p => p.RequireRole(RoleNames.Admin)));
            // Creator role: resource-based CanManageFilm policy (resource = FilmOwnership). See FilmOwnershipHandler.
            builder.Services.AddFilmManagementAuthorization();
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen();
            // Output-cache the public marketing pages. Only endpoints carrying [OutputCache(PolicyName=
            // "MarketingPage")] are cached (no base policy) — every existing API/SPA route is untouched.
            // Vary by the {slug} route value; a 5-min safety-net expiry backs the per-slug tag eviction
            // that L3 Publish will trigger (IOutputCacheStore.EvictByTagAsync("page:{slug}")).
            builder.Services.AddOutputCache(options =>
            {
                // KAN-136: an SSR page embeds the entry-notice overlay per visitor (cookie + language), so
                // the cache key carries exactly what the overlay varies on — a constant "off" while the
                // notice is disabled, which leaves the cache behaving as before.
                options.AddPolicy("MarketingPage", policy => policy
                    .Expire(TimeSpan.FromMinutes(5))
                    .SetVaryByRouteValue("slug")
                    .VaryByValue(ctx => new KeyValuePair<string, string>("entry-notice",
                        ctx.RequestServices.GetRequiredService<MyHub.VideoHosting.API.Helpers.IEntryNoticeRenderer>()
                            .CacheVaryKey(ctx.Request))));
            });

            var app = builder.Build();

            // Must run before auth/redirect middleware so the forwarded scheme (https) is applied.
            app.UseForwardedHeaders();
            app.UseFrameProtection();
            // RR-API-11: every /account response is Cache-Control: no-store, and a body-less error there
            // (e.g. the 415 endpoint selection returns for a [Consumes] mismatch) becomes ProblemDetails with a code.
            app.UseAccountApiResponses();

            var localizationOptions = app.Services.GetService<IOptions<RequestLocalizationOptions>>()?.Value;
            if (localizationOptions != null)
            {
                app.UseRequestLocalization(localizationOptions);
            }
            // DB migrate + seed runs against whatever DefaultConnection points at — in Testing that is the
            // ephemeral Testcontainers Postgres (real schema incl. the partial unique index), so the seam
            // still exercises the real migrations rather than a SQLite/InMemory approximation.
            app.MigrateAndPopulateDatabase(adminEmail, adminPassword);
            // The Hangfire dashboard + server are startup dial-outs (poll storage, serve UI). Skipped under
            // Testing; job scheduling is asserted against storage without a running server.
            if (!isTesting)
            {
                app.UseHangfireDashboard("/hangfire", new DashboardOptions
                {
                    Authorization = new[] { new HangfireDashboardAuthorizationFilter() }
                });
                app.UseHangfireServer();

                // KAN-172: hourly Stripe reconciliation — processes events Stripe holds that the consumer never
                // completed (the mailbox acks Stripe before consumption, so Stripe itself never retries those).
                app.Services.GetRequiredService<IRecurringJobManager>().AddOrUpdate<StripeEventReconciliationJob>(
                    StripeEventReconciliationJob.RecurringJobId, job => job.RunAsync(CancellationToken.None), Cron.Hourly());
            }

            // KAN-149: developer page in Development; elsewhere a ProblemDetails 500 with only a generic
            // title + traceId (no exception detail). See ExceptionHandlingExtensions.
            app.UseMyHubExceptionHandling(app.Environment);
            if (app.Environment.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI();
            }
            else
            {
                app.UseHsts();
            }

            if (app.Environment.IsDevelopment())
            {
                app.UseCors(AccountApiExtensions.DevelopmentCorsPolicy);
            }
            else
            {
                app.UseCors(AccountApiExtensions.ProductionCorsPolicy);
            }

            app.UseHttpsRedirection();

            // Empty error responses (status >= 400, no body), RR-API-21: browser navigations ->
            // 302 {SpaBaseUrl}/error?status=<int>, everything else -> application/problem+json. See StatusCodeHandlingExtensions.
            app.UseMyHubStatusCodeHandling(authOptions);

            app.UseStaticFiles();

            // KAN-182: after UseForwardedHeaders (partition key = client IP) and routing; before authentication so a
            // rejected request costs no auth work.
            app.UseMyHubRateLimiting();

            app.UseAuthentication();
            app.UseAuthorization();

            // After routing/CORS/auth, before the endpoints: only the [OutputCache]-tagged marketing
            // route is affected; all other endpoints pass straight through.
            app.UseOutputCache();

            app.MapControllers();
            // Unauthenticated by design (external monitor); the response carries statuses only.
            app.MapMyHubHealthChecks();

            app.Run();
        }

        // Same precedence as the TRANSCODE_* timeouts in Main: the flat env var wins, the nested appsettings
        // key is the fallback. Public (not inlined in Main) only so the precedence is unit-testable.
        public static TranscodeThreadOptions ReadTranscodeThreadOptions(IConfiguration configuration) => new()
        {
            FfmpegThreads = configuration.GetValue("TRANSCODE_FFMPEG_THREADS",
                configuration.GetValue("Transcode:FfmpegThreads", TranscodeThreadOptions.AutoFfmpegThreads))
        };
    }
}