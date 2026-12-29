using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.Email;
using MyHub.VideoHosting.Services.IdP;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests.IdP
{
    /// <summary>
    /// The real Identity stack (UserManager, SignInManager, token providers) over the EF in-memory store, configured
    /// like DALExtensions (RequireConfirmedAccount, default token providers), with a cookie jar standing in for the
    /// cookie handlers. Lockout after <see cref="MaxFailedAttempts"/> failures so tests reach it quickly.
    /// </summary>
    internal sealed class IdentityServiceHarness : IDisposable
    {
        public const int MaxFailedAttempts = 3;
        public const string Password = "Harness!Passw0rd";

        public ServiceProvider Provider { get; }
        public CookieJar Jar { get; } = new();
        public RecordingEmailService Email { get; } = new();
        public Recorder<IRefreshTokenService> RefreshTokens { get; } = Recorder<IRefreshTokenService>.Create();
        public CapturingLogs Logs { get; } = new();
        public LockoutAlertLedger Ledger { get; } = new();
        /// <summary>The clock of the context (user timestamps) and of the sign-in service.</summary>
        public TestClock Clock { get; } = new();
        public UserManager<MyHubUser> Users { get; }
        public SignInManager<MyHubUser> SignIn { get; }
        public HttpContext Http { get; }

        public IdentityServiceHarness(Dictionary<string, string?>? configuration = null)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(configuration ?? new()).Build());
            services.AddSingleton<TimeProvider>(Clock);
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
            services.AddIdentity<MyHubUser, IdentityRole>(o =>
                {
                    o.SignIn.RequireConfirmedAccount = true;
                    o.Tokens.AuthenticatorTokenProvider = TokenOptions.DefaultAuthenticatorProvider;
                    o.Lockout.MaxFailedAccessAttempts = MaxFailedAttempts;
                    o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
                })
                .AddEntityFrameworkStores<AppDbContext>()
                .AddDefaultTokenProviders();
            services.AddSingleton<IAuthenticationService>(Jar);
            services.AddSingleton<IEmailService>(Email);
            services.AddSingleton(Ledger);
            services.AddSingleton(RefreshTokens.Proxy);
            var accessor = new HttpContextAccessor();
            services.AddSingleton<IHttpContextAccessor>(accessor);

            Provider = services.BuildServiceProvider();
            Http = new DefaultHttpContext { RequestServices = Provider };
            accessor.HttpContext = Http;
            Users = Provider.GetRequiredService<UserManager<MyHubUser>>();
            SignIn = Provider.GetRequiredService<SignInManager<MyHubUser>>();
            // Pinned: the accessor is AsyncLocal, so a harness built inside an async helper would lose it.
            SignIn.Context = Http;
        }

        public AccountLockoutAlerts Alerts() => new(Users, Ledger, Provider.GetRequiredService<IServiceScopeFactory>(),
            Provider.GetRequiredService<IConfiguration>(), Provider.GetRequiredService<ILogger<AccountLockoutAlerts>>());

        public AccountManageService ManageService() => new(SignIn, Users, RefreshTokens.Proxy, Alerts());

        public AccountSignInService SignInService() =>
            new(SignIn, Users, Provider.GetRequiredService<IPasswordHasher<MyHubUser>>(), Alerts(), Clock,
                Provider.GetRequiredService<ILogger<AccountSignInService>>());

        public AccountPasswordResetService PasswordResetService() => new(Users, RefreshTokens.Proxy);

        public async Task<MyHubUser> CreateUserAsync(string email = "viewer@example.com", bool confirmed = true,
            string? password = Password, bool admin = false)
        {
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = confirmed, StripeCustomerId = "" };
            var created = password == null ? await Users.CreateAsync(user) : await Users.CreateAsync(user, password);
            if (!created.Succeeded) throw new InvalidOperationException(string.Join(", ", created.Errors.Select(e => e.Code)));
            if (admin)
            {
                var roles = Provider.GetRequiredService<RoleManager<IdentityRole>>();
                if (!await roles.RoleExistsAsync(RoleNames.Admin)) await roles.CreateAsync(new IdentityRole(RoleNames.Admin));
                await Users.AddToRoleAsync(user, RoleNames.Admin);
            }
            return user;
        }

        /// <summary>Enables 2FA with an authenticator key and returns the key.</summary>
        public async Task<string> EnableAuthenticatorAsync(MyHubUser user)
        {
            await Users.ResetAuthenticatorKeyAsync(user);
            await Users.SetTwoFactorEnabledAsync(user, true);
            return (await Users.GetAuthenticatorKeyAsync(user))!;
        }

        /// <summary>Locks the user out by failing the password check until the limit.</summary>
        public async Task LockOutAsync(MyHubUser user)
        {
            for (var i = 0; i < MaxFailedAttempts; i++) await Users.AccessFailedAsync(user);
        }

        public async Task<MyHubUser> ReloadAsync(MyHubUser user) => (await Users.FindByIdAsync(user.Id))!;

        /// <summary>The row as stored, bypassing the change tracker (ReloadAsync returns the tracked, possibly modified, entity).</summary>
        public Task<MyHubUser> StoredAsync(MyHubUser user)
            => Provider.GetRequiredService<AppDbContext>().Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);

        /// <summary>Waits for background sends, at most <paramref name="maxMs"/>. To assert "nothing sent", pass a short wait.</summary>
        public async Task<IReadOnlyList<RecordingEmailService.Sent>> WaitForMailsAsync(int count, int maxMs = 5000)
        {
            for (var waited = 0; waited < maxMs && Email.Mails.Count < count; waited += 25) await Task.Delay(25);
            return Email.Mails.ToList();
        }

        public void Dispose() => Provider.Dispose();

        /// <summary>The cookie handlers, reduced to "the principal last signed in under each scheme".</summary>
        internal sealed class CookieJar : IAuthenticationService
        {
            private readonly ConcurrentDictionary<string, (ClaimsPrincipal Principal, AuthenticationProperties? Properties)> _cookies = new();
            public List<(string Action, string Scheme)> Log { get; } = new();

            public bool Has(string scheme) => _cookies.ContainsKey(scheme);
            public ClaimsPrincipal? Principal(string scheme) => _cookies.TryGetValue(scheme, out var c) ? c.Principal : null;
            public void Set(string scheme, ClaimsPrincipal principal) => _cookies[scheme] = (principal, new AuthenticationProperties());

            public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
                => Task.FromResult(scheme != null && _cookies.TryGetValue(scheme, out var c)
                    ? AuthenticateResult.Success(new AuthenticationTicket(c.Principal, c.Properties ?? new AuthenticationProperties(), scheme))
                    : AuthenticateResult.NoResult());

            public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
            {
                Log.Add(("signin", scheme!));
                _cookies[scheme!] = (principal, properties);
                return Task.CompletedTask;
            }

            public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            {
                Log.Add(("signout", scheme!));
                _cookies.TryRemove(scheme!, out _);
                return Task.CompletedTask;
            }

            public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
            public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        }

        internal sealed class RecordingEmailService : IEmailService
        {
            public sealed record Sent(string To, string Subject, string Introduction, string Message, string WebsiteName);

            public ConcurrentQueue<Sent> Mails { get; } = new();
            public bool Result { get; set; } = true;

            public Task<bool> SendEmailAsync(string recipientEmail, string subject, string introduction, string message, string websiteName)
            {
                Mails.Enqueue(new Sent(recipientEmail, subject, introduction, message, websiteName));
                return Task.FromResult(Result);
            }

            public Task<bool> SendAccountActivationEmailAsync(string recipientEmail, string subject, string introduction, string websiteUrl, string websiteName, string accountActivationLink) => Task.FromResult(true);
            public Task<bool> SendEmailChangeLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string emailChangeLink) => Task.FromResult(true);
            public Task<bool> SendResetPasswordLinkAsync(string recipientEmail, string subject, string introduction, string websiteName, string resetPasswordLink) => Task.FromResult(true);
            public Task<bool> SendInvoiceAsync(string recipientEmail, string invoiceNo, string websiteName, Attachement attachment, string? language = null) => Task.FromResult(true);
        }

        internal sealed class CapturingLogs : ILoggerProvider
        {
            public sealed record Entry(LogLevel Level, EventId EventId, string Category, string Message);

            public ConcurrentQueue<Entry> Entries { get; } = new();
            public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
            public void Dispose() { }

            private sealed class Logger : ILogger
            {
                private readonly CapturingLogs _owner;
                private readonly string _category;
                public Logger(CapturingLogs owner, string category) { _owner = owner; _category = category; }
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                    => _owner.Entries.Enqueue(new Entry(logLevel, eventId, _category, formatter(state, exception)));
            }
        }
    }

    /// <summary>RFC 6238 TOTP, independent of Identity's internal implementation (same as the integration suite's).</summary>
    internal static class TotpCode
    {
        public static string Compute(string base32Key, int stepOffset = 0)
        {
            var key = Base32Decode(base32Key.Replace(" ", string.Empty).ToUpperInvariant());
            var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + stepOffset;
            var counter = BitConverter.GetBytes(step);
            if (BitConverter.IsLittleEndian) Array.Reverse(counter);
            var hash = HMACSHA1.HashData(key, counter);
            var offset = hash[^1] & 0x0F;
            var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
            return (binary % 1_000_000).ToString("D6");
        }

        /// <summary>A six-digit code that is not valid for the key in the window Identity accepts.</summary>
        public static string Wrong(string base32Key)
        {
            var valid = Enumerable.Range(-3, 7).Select(o => Compute(base32Key, o)).ToHashSet();
            return Enumerable.Range(0, 1_000_000).Select(i => i.ToString("D6")).First(c => !valid.Contains(c));
        }

        private static byte[] Base32Decode(string input)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            input = input.TrimEnd('=');
            var output = new List<byte>(input.Length * 5 / 8);
            int buffer = 0, bits = 0;
            foreach (var c in input)
            {
                var v = alphabet.IndexOf(c);
                if (v < 0) throw new FormatException($"invalid base32 character '{c}'");
                buffer = (buffer << 5) | v;
                bits += 5;
                if (bits >= 8)
                {
                    bits -= 8;
                    output.Add((byte)(buffer >> bits));
                }
            }
            return output.ToArray();
        }
    }
}
