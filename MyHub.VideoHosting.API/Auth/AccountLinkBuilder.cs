using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// Produces every absolute account URL the API hands out (email links, redirects, marketing CTAs): the SPA routes
    /// <c>{SpaBaseUrl}/account/...</c> (RR-API-10, design §1.3 / §2.6 / §2.8). No link carries a <c>returnUrl</c>.
    /// <c>code</c> values are the base64url Identity tokens the callers already produce; every query value is escaped here.
    /// </summary>
    public interface IAccountLinkBuilder
    {
        string ConfirmEmail(string userId, string code);
        string ResetPassword(string code);
        string ConfirmEmailChange(string userId, string email, string code);
        string Register();
        string Manage();
        string Login();

        /// <summary>
        /// Stripe Connect AccountLink <c>refresh_url</c> (RR-API-20): <c>{SpaBaseUrl}/admin/payments/onboarding-refresh</c>,
        /// the SPA route that offers the admin a fresh link (design §2.2 "Admin Stripe onboarding", §2.6).
        /// </summary>
        string StripeOnboardingRefresh();
        /// <summary>The SPA <c>/login</c> LoginLanding route, which starts the PKCE <c>login()</c> (design §2.4 cookie
        /// challenge). Unlike <see cref="Login"/>, this never points at the credential form.</summary>
        string LoginLanding();
        /// <summary>The SPA <c>/logout</c> route (which calls <c>POST /account/logout</c>).</summary>
        string Logout();
    }

    /// <inheritdoc cref="IAccountLinkBuilder"/>
    public sealed class AccountLinkBuilder : IAccountLinkBuilder, IStripeOnboardingLinkTargets
    {
        public const string SpaLoginLandingPath = "/login";
        public const string SpaLogoutPath = "/logout";

        private readonly string _base;
        private readonly string _spaLoginPath;

        /// <param name="options">Validated options from <see cref="AuthOptions.Read"/>.</param>
        public AccountLinkBuilder(AuthOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            _base = options.SpaBaseUrl.TrimEnd('/');
            _spaLoginPath = options.SpaLoginPath;
        }

        public string ConfirmEmail(string userId, string code)
            => Build("/account/confirm-email", ("userId", userId), ("code", code));

        public string ResetPassword(string code) => Build("/account/reset-password", ("code", code));

        public string ConfirmEmailChange(string userId, string email, string code)
            => Build("/account/confirm-email-change", ("userId", userId), ("email", email), ("code", code));

        public string Register() => Build("/account/register");

        public string Manage() => Build("/account/manage");

        // The SPA login screen without a login_challenge; per design §2.4 it then starts its own PKCE login().
        public string Login() => Build(_spaLoginPath);

        public string StripeOnboardingRefresh() => Build("/admin/payments/onboarding-refresh");

        string IStripeOnboardingLinkTargets.RefreshUrl => StripeOnboardingRefresh();

        public string LoginLanding() => Build(SpaLoginLandingPath);

        public string Logout() => Build(SpaLogoutPath);

        private string Build(string path, params (string Name, string Value)[] query)
        {
            if (query.Length == 0) return _base + path;
            var pairs = query.Select(q => $"{q.Name}={Uri.EscapeDataString(q.Value ?? throw new ArgumentNullException(q.Name))}");
            return $"{_base}{path}?{string.Join("&", pairs)}";
        }
    }
}
