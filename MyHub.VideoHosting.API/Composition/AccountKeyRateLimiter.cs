using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

namespace MyHub.VideoHosting.API.Composition
{
    /// <summary>
    /// KAN-233 (RR-API-12, design razor-removal §2.2): fixed-window limits keyed by ACCOUNT rather than client IP, so
    /// an attacker spreading requests over many IPs (a botnet) still gets a bounded number of attempts per account.
    /// <para>
    /// The per-IP <c>Account*</c> middleware policies cannot do this: partition functions are synchronous and run
    /// before model binding, so they cannot read the JSON body. The /account handlers therefore acquire a permit here
    /// <b>inside the handler</b>, after binding and before any account lookup:
    /// <list type="bullet">
    /// <item><see cref="TryAcquireForEmail"/>: keyed on a SHA-256 hash of the <b>normalized submitted email</b>. There is
    /// deliberately no existence check, so an existing and a non-existing address behave identically (no
    /// enumeration through the limiter), and the raw address is never held as a key.</item>
    /// <item><see cref="TryAcquireForUser"/>: keyed on a user id the server already trusts — the partial-auth user of
    /// <c>Identity.TwoFactorUserId</c> (2FA / recovery) or the signed-in user (manage).</item>
    /// </list>
    /// </para>
    /// <para>
    /// Limits are the same <c>RateLimiting:&lt;Policy&gt;:{PermitLimit,WindowSeconds}</c> settings as the middleware
    /// policies (<see cref="RateLimitSettings"/>); a rejection is answered with
    /// <see cref="RateLimitingExtensions.WriteTooManyRequestsAsync"/> (429 <c>rate_limited</c> + <c>Retry-After</c>).
    /// Known limitation: buckets live in process memory — per process, reset by a restart.
    /// </para>
    /// </summary>
    public sealed class AccountKeyRateLimiter : IDisposable
    {
        private const string EmailPrefix = "email:";
        private const string UserPrefix = "user:";

        private readonly PartitionedRateLimiter<(string Policy, string Key)> _limiter;

        public AccountKeyRateLimiter(RateLimitSettings settings)
        {
            _limiter = PartitionedRateLimiter.Create<(string Policy, string Key), (string Policy, string Key)>(key =>
            {
                var limits = settings[key.Policy];
                return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = limits.PermitLimit,
                    Window = TimeSpan.FromSeconds(limits.WindowSeconds),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });
            });
        }

        /// <summary>
        /// Takes one permit from the bucket of <paramref name="policy"/> for the submitted <paramref name="email"/>
        /// (normalized, then hashed; see <see cref="EmailKey"/>). FALSE = over the limit; <paramref name="retryAfterSeconds"/>
        /// then carries the wait (whole seconds, at least 1) when known.
        /// </summary>
        public bool TryAcquireForEmail(string policy, string? email, out int? retryAfterSeconds)
            => TryAcquire(policy, EmailPrefix + EmailKey(email), out retryAfterSeconds);

        /// <summary>
        /// Takes one permit from the bucket of <paramref name="policy"/> for a server-trusted <paramref name="userId"/>
        /// (case-normalized so one account has one bucket).
        /// </summary>
        public bool TryAcquireForUser(string policy, string userId, out int? retryAfterSeconds)
        {
            ArgumentException.ThrowIfNullOrEmpty(userId);
            return TryAcquire(policy, UserPrefix + userId.Trim().ToLowerInvariant(), out retryAfterSeconds);
        }

        /// <summary>
        /// The bucket key for a submitted email: trimmed, Unicode NFC, upper-invariant (as Identity's
        /// <c>UpperInvariantLookupNormalizer</c> normalizes emails), then SHA-256, base64url. The input is NOT looked up;
        /// a null/blank email maps to the hash of the empty string (one shared bucket for malformed requests).
        /// </summary>
        public static string EmailKey(string? email)
        {
            var normalized = (email ?? string.Empty).Trim().Normalize(NormalizationForm.FormC).ToUpperInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private bool TryAcquire(string policy, string key, out int? retryAfterSeconds)
        {
            using var lease = _limiter.AttemptAcquire((policy, key));
            retryAfterSeconds = null;
            if (lease.IsAcquired) return true;
            if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            return false;
        }

        public void Dispose() => _limiter.Dispose();
    }
}
