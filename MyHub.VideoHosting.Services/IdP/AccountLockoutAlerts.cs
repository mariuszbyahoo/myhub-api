using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.Services.IdP
{
    /// <summary>
    /// KAN-235 (design razor-removal §2.2, amendment A3): reacts when an account ENTERS the locked state — a transition,
    /// not every attempt rejected while locked — whatever caused it (password, 2FA code, recovery code, and later the
    /// step-up password of the manage endpoints):
    /// <list type="bullet">
    /// <item>every account: one "account locked" email to the account's own address per lockout window;</item>
    /// <item>an account in <see cref="RoleNames.Admin"/>: a Warning with <see cref="AdminAccountLockedOutEvent"/>
    /// (user id, client IP, lockout end — never the email or password) and one alert email to <c>AdminEmail</c>
    /// (env <c>ADMIN_EMAIL</c>) per lockout window.</item>
    /// </list>
    /// Mail is sent off the request path (a fresh DI scope), so the 5th failed attempt is not measurably slower than
    /// an attempt against an unknown email (no timing-based enumeration). "Once per window" is enforced by
    /// <see cref="LockoutAlertLedger"/> (in process memory).
    /// </summary>
    public sealed class AccountLockoutAlerts
    {
        /// <summary>Stable event id for log-based alerting. Never renumber.</summary>
        public static readonly EventId AdminAccountLockedOutEvent = new(4101, "AdminAccountLockedOut");

        public const string AdminEmailKey = "AdminEmail";
        public const string WebsiteNameKey = "WebsiteName";

        private readonly UserManager<MyHubUser> _users;
        private readonly LockoutAlertLedger _ledger;
        private readonly IServiceScopeFactory _scopes;
        private readonly IConfiguration _configuration;
        private readonly ILogger<AccountLockoutAlerts> _logger;

        public AccountLockoutAlerts(UserManager<MyHubUser> users, LockoutAlertLedger ledger, IServiceScopeFactory scopes,
            IConfiguration configuration, ILogger<AccountLockoutAlerts> logger)
        {
            _users = users;
            _ledger = ledger;
            _scopes = scopes;
            _configuration = configuration;
            _logger = logger;
        }

        /// <summary>
        /// Call after a rejected sign-in attempt. <paramref name="wasLockedOut"/> is the state read BEFORE the
        /// attempt; only a not-locked → locked transition (deduplicated per lockout window) alerts.
        /// </summary>
        public async Task OnRejectedAttemptAsync(MyHubUser user, bool wasLockedOut, string? clientIp)
        {
            if (wasLockedOut || !await _users.IsLockedOutAsync(user)) return;
            var lockoutEnd = await _users.GetLockoutEndDateAsync(user) ?? DateTimeOffset.UtcNow;
            if (!_ledger.TryClaim(user.Id, lockoutEnd)) return;

            var isAdmin = await _users.IsInRoleAsync(user, RoleNames.Admin);
            var adminEmail = _configuration[AdminEmailKey];
            var websiteName = _configuration[WebsiteNameKey] ?? "MyHub";
            var mails = new List<(string To, string Subject, string Intro, string Body)>();

            if (isAdmin)
            {
                _logger.LogWarning(AdminAccountLockedOutEvent,
                    "Admin account {UserId} locked out (client IP {ClientIp}) until {LockoutEnd:o}.",
                    user.Id, clientIp ?? "unknown", lockoutEnd);
                if (!string.IsNullOrWhiteSpace(adminEmail))
                    mails.Add((adminEmail, $"[{websiteName}] Admin account locked out",
                        "Security alert",
                        $"An administrator account (user id {user.Id}) was locked out after repeated failed sign-in attempts " +
                        $"from client IP {clientIp ?? "unknown"}. The lockout ends at {lockoutEnd:u}. " +
                        "If this was not you, someone may be guessing the password; consider raising the lockout threshold."));
            }
            else
            {
                _logger.LogInformation("Account {UserId} locked out until {LockoutEnd:o}.", user.Id, lockoutEnd);
            }

            // The account's own notice. Skipped when the admin alert already goes to the same address.
            var ownEmail = user.Email;
            var ownIsAdminAddress = isAdmin && string.Equals(ownEmail, adminEmail, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(ownEmail) && !ownIsAdminAddress)
                mails.Add((ownEmail, $"Your {websiteName} account was temporarily locked",
                    "Security notice",
                    $"Your account was temporarily locked after several failed sign-in attempts. " +
                    $"You can sign in again after {lockoutEnd:u}. If this was not you, consider resetting your password."));

            if (mails.Count > 0) _ = SendInBackground(mails, websiteName);
        }

        private Task SendInBackground(IReadOnlyList<(string To, string Subject, string Intro, string Body)> mails, string websiteName)
            => Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
                    foreach (var m in mails)
                        if (!await email.SendEmailAsync(m.To, m.Subject, m.Intro, m.Body, websiteName))
                            _logger.LogError("Lockout notification email could not be sent.");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Lockout notification email failed.");
                }
            });
    }

    /// <summary>
    /// "At most one alert per lockout window": remembers, per user id, the lockout end already alerted for. A claim
    /// succeeds only when no alerted window is still running. Process memory — a restart forgets it, which can at
    /// worst repeat one alert (the transition check in <see cref="AccountLockoutAlerts"/> still applies).
    /// </summary>
    public sealed class LockoutAlertLedger
    {
        private const int PruneThreshold = 1024;
        private readonly Dictionary<string, DateTimeOffset> _alerted = new(StringComparer.Ordinal);
        private readonly object _gate = new();
        private readonly TimeProvider _time;

        public LockoutAlertLedger(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

        public bool TryClaim(string userId, DateTimeOffset lockoutEnd)
        {
            var now = _time.GetUtcNow();
            lock (_gate)
            {
                if (_alerted.TryGetValue(userId, out var alertedEnd) && alertedEnd > now) return false;
                if (_alerted.Count >= PruneThreshold)
                    foreach (var expired in _alerted.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                        _alerted.Remove(expired);
                _alerted[userId] = lockoutEnd;
                return true;
            }
        }
    }
}
