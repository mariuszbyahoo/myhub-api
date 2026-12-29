using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// KAN-235 (RR-API-13, design §2.2/§2.3): Identity lockout and cookie attributes, set explicitly instead of relying on
    /// framework defaults.
    /// <list type="bullet">
    /// <item>Lockout: <c>Auth:Lockout:MaxFailedAccessAttempts</c> (default 5) failures lock the account for
    /// <c>Auth:Lockout:LockoutMinutes</c> (default 5). Counted by password, 2FA and recovery-code failures. Non-positive values stop startup.</item>
    /// <item>Cookies <c>.AspNetCore.Identity.Application</c>, <c>Identity.TwoFactorUserId</c>,
    /// <c>Identity.TwoFactorRememberMe</c>: host-only (no Domain), HttpOnly, Secure, SameSite=Lax, Path=/.</item>
    /// </list>
    /// </summary>
    public sealed record IdentitySecuritySettings(int MaxFailedAccessAttempts, int LockoutMinutes)
    {
        public const string MaxFailedAccessAttemptsKey = "Auth:Lockout:MaxFailedAccessAttempts";
        public const string LockoutMinutesKey = "Auth:Lockout:LockoutMinutes";
        public const int DefaultMaxFailedAccessAttempts = 5;
        public const int DefaultLockoutMinutes = 5;

        /// <exception cref="InvalidOperationException">A configured value is not a positive integer.</exception>
        public static IdentitySecuritySettings Read(IConfiguration configuration)
            => new(ReadPositive(configuration, MaxFailedAccessAttemptsKey, DefaultMaxFailedAccessAttempts),
                   ReadPositive(configuration, LockoutMinutesKey, DefaultLockoutMinutes));

        public void ApplyLockout(LockoutOptions lockout)
        {
            lockout.AllowedForNewUsers = true;
            lockout.MaxFailedAccessAttempts = MaxFailedAccessAttempts;
            lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(LockoutMinutes);
        }

        /// <summary>Host-only, HttpOnly, Secure, SameSite=Lax (design §2.3).</summary>
        public static void ApplyCookie(CookieAuthenticationOptions options)
        {
            options.Cookie.Domain = null;
            options.Cookie.Path = "/";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
        }

        public void Register(IServiceCollection services)
        {
            services.AddSingleton(this);
            services.Configure<IdentityOptions>(o => ApplyLockout(o.Lockout));
            // The application cookie is configured together with its challenge redirects in Program.cs.
            services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme, ApplyCookie);
            services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorRememberMeScheme, ApplyCookie);
        }

        private static int ReadPositive(IConfiguration configuration, string key, int fallback)
        {
            var raw = configuration[key];
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            if (int.TryParse(raw, out var value) && value > 0) return value;
            throw new InvalidOperationException($"Configuration value '{key}' must be a positive integer.");
        }
    }
}
