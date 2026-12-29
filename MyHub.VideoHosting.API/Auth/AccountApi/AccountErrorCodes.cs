namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// RR-API-11 (design §2.2): the stable machine keys carried in the <c>code</c> member of every <c>/account</c>
    /// ProblemDetails. The SPA maps them to localized copy, so they are a public contract: add codes, never rename
    /// or reuse one. Documented in <c>docs/api/auth.md</c> §7.
    /// </summary>
    public static class AccountErrorCodes
    {
        // Domain codes (design §2.2).
        public const string InvalidCredentials = "invalid_credentials";
        public const string EmailNotConfirmed = "email_not_confirmed";
        public const string InvalidTwoFactorCode = "invalid_two_factor_code";
        public const string TwoFactorSessionExpired = "two_factor_session_expired";
        public const string InvalidRecoveryCode = "invalid_recovery_code";
        public const string ValidationFailed = "validation_failed";
        public const string DisposableEmail = "disposable_email";
        public const string InvalidOrExpiredLink = "invalid_or_expired_link";
        public const string LoginChallengeInvalid = "login_challenge_invalid";
        public const string CsrfFailed = "csrf_failed";
        public const string RateLimited = "rate_limited";
        public const string IncorrectPassword = "incorrect_password";
        public const string TwoFactorNotEnabled = "two_factor_not_enabled";
        public const string EmailUnchanged = "email_unchanged";

        // Generic codes, filled in for framework-produced problems that carry no domain code
        // (see AccountProblems.DefaultCodeFor), so every /account error has a `code`.
        public const string BadRequest = "bad_request";
        public const string Unauthorized = "unauthorized";
        public const string Forbidden = "forbidden";
        public const string NotFound = "not_found";
        public const string MethodNotAllowed = "method_not_allowed";
        public const string UnsupportedMediaType = "unsupported_media_type";
        public const string ServerError = "server_error";

        /// <summary>The key under <c>errors</c> that carries Identity password-policy codes (<c>PasswordTooShort</c>, ...).</summary>
        public const string PasswordField = "password";
    }
}
