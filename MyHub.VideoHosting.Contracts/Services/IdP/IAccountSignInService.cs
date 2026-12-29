namespace MyHub.VideoHosting.Contracts.Services.IdP
{
    /// <summary>Outcome of an <see cref="IAccountSignInService"/> step; the /account controller maps it to HTTP.</summary>
    public enum AccountSignInStatus
    {
        /// <summary>The Identity application cookie was issued (or the caller was already signed in as this user).</summary>
        SignedIn,
        /// <summary>The password verified; the partial cookie <c>Identity.TwoFactorUserId</c> was issued.</summary>
        TwoFactorRequired,
        /// <summary>Unknown email, wrong password or a locked-out account. Deliberately one value (no enumeration).</summary>
        InvalidCredentials,
        /// <summary>The password verified but the email is not confirmed.</summary>
        EmailNotConfirmed,
        /// <summary>Wrong (or locked-out) TOTP code.</summary>
        InvalidTwoFactorCode,
        /// <summary>Wrong, already used (or locked-out) recovery code.</summary>
        InvalidRecoveryCode,
        /// <summary>No (or an expired) partial-auth cookie: the password step must be repeated.</summary>
        TwoFactorSessionExpired,
    }

    /// <summary>The Identity session as seen by <c>GET /account/session</c>.</summary>
    public sealed record AccountSessionInfo(bool Authenticated, string? Email, bool TwoFactorPending, bool? EmailConfirmed);

    /// <summary>
    /// KAN-235 (RR-API-13, design razor-removal §2.2 "Sign-in"): the sign-in steps behind the /account JSON API —
    /// password, TOTP and recovery code — with password lockout on and the lockout alerts (A3). Cookies are issued
    /// on the current HTTP context; no token is ever returned (tokens only via /auth/authorize + PKCE).
    /// </summary>
    public interface IAccountSignInService
    {
        Task<AccountSessionInfo> GetSessionAsync();

        /// <summary>The user id held by a valid partial-auth cookie (<c>Identity.TwoFactorUserId</c>), else null.</summary>
        Task<string?> GetTwoFactorUserIdAsync();

        Task<AccountSignInStatus> PasswordSignInAsync(string email, string password, bool rememberMe, string? clientIp);

        Task<AccountSignInStatus> TwoFactorSignInAsync(string code, bool rememberMe, bool rememberBrowser, string? clientIp);

        Task<AccountSignInStatus> RecoveryCodeSignInAsync(string recoveryCode, string? clientIp);
    }
}
