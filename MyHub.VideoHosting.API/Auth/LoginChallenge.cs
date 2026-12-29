using System.Security.Cryptography;
using System.Text.Json;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>The already-validated <c>/auth/authorize</c> request carried inside a <c>login_challenge</c>.</summary>
    public sealed record LoginChallengePayload(
        string ClientId,
        string RedirectUri,
        string ResponseType,
        string State,
        string CodeChallenge,
        string CodeChallengeMethod);

    /// <summary>
    /// KAN-238 (RR-API-14, design razor-removal §2.4): the opaque <c>login_challenge</c> that carries an unauthenticated
    /// <c>/auth/authorize</c> request through the SPA login screens.
    /// <list type="bullet">
    /// <item><see cref="Issue"/>: <c>ITimeLimitedDataProtector("MyHub.Auth.LoginChallenge.v1")</c> over the JSON payload,
    /// lifetime <c>Auth:LoginChallengeLifetimeMinutes</c>, base64url. Data Protection keys persist on <c>/keys</c>, so a
    /// challenge survives a restart.</item>
    /// <item><see cref="ResolveNextAsync"/>: unprotect (tampered, expired or protected under another purpose → null),
    /// re-validate client_id + redirect_uri against the DB (a redirect_uri deregistered after issuance → null), then build
    /// <c>{ApiUrl}/auth/authorize?</c> from the payload ONLY, every parameter URL-encoded on its own. No client-supplied
    /// URL is ever accepted, so there is no open redirect.</item>
    /// </list>
    /// The challenge is not a credential: it only references an authorize request whose parameters were in the URL anyway.
    /// </summary>
    public interface ILoginChallengeService
    {
        /// <summary>The base64url <c>login_challenge</c> for an authorize request that passed validation.</summary>
        string Issue(LoginChallengePayload payload);

        /// <summary>The absolute <c>next</c> URL, or null when the challenge is invalid (→ 400 <c>login_challenge_invalid</c>).</summary>
        Task<string?> ResolveNextAsync(string loginChallenge);
    }

    public sealed class LoginChallengeService : ILoginChallengeService
    {
        public const string Purpose = "MyHub.Auth.LoginChallenge.v1";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly ITimeLimitedDataProtector _protector;
        private readonly AuthOptions _options;
        private readonly IOAuthClientService _clients;
        private readonly string _apiBase;
        private readonly ILogger<LoginChallengeService> _logger;

        public LoginChallengeService(IDataProtectionProvider dataProtection, AuthOptions options, IOAuthClientService clients,
            IConfiguration configuration, ILogger<LoginChallengeService> logger)
        {
            _protector = dataProtection.CreateProtector(Purpose).ToTimeLimitedDataProtector();
            _options = options;
            _clients = clients;
            _logger = logger;
            // Validated as an absolute https origin at startup (AuthOptions); only trimmed here.
            _apiBase = (configuration[AuthOptions.ApiUrlKey] ?? string.Empty).Trim().TrimEnd('/');
        }

        public string Issue(LoginChallengePayload payload)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
            var protectedBytes = _protector.Protect(json, DateTimeOffset.UtcNow.AddMinutes(_options.LoginChallengeLifetimeMinutes));
            return WebEncoders.Base64UrlEncode(protectedBytes);
        }

        public async Task<string?> ResolveNextAsync(string loginChallenge)
        {
            var payload = Unprotect(loginChallenge);
            if (payload == null) return null;

            // Re-validate against the DB at use time: the client or its redirect_uri may have changed since issuance.
            if (!Guid.TryParse(payload.ClientId, out var clientGuid) || clientGuid == Guid.Empty
                || await _clients.FindByClientIdAsync(clientGuid) == null
                || !await _clients.IsRedirectUriPresentInDatabase(payload.RedirectUri)
                || !await _clients.WasRedirectUriRegisteredToClient(payload.RedirectUri, payload.ClientId))
            {
                _logger.LogInformation("login_challenge rejected on re-validation: client_id or redirect_uri no longer registered.");
                return null;
            }

            return _apiBase + "/auth/authorize" + QueryString.Create(new[]
            {
                new KeyValuePair<string, string?>("client_id", payload.ClientId),
                new KeyValuePair<string, string?>("redirect_uri", payload.RedirectUri),
                new KeyValuePair<string, string?>("response_type", payload.ResponseType),
                new KeyValuePair<string, string?>("state", payload.State),
                new KeyValuePair<string, string?>("code_challenge", payload.CodeChallenge),
                new KeyValuePair<string, string?>("code_challenge_method", payload.CodeChallengeMethod),
            }).ToUriComponent();
        }

        private LoginChallengePayload? Unprotect(string loginChallenge)
        {
            try
            {
                var bytes = _protector.Unprotect(WebEncoders.Base64UrlDecode(loginChallenge), out _);
                var payload = JsonSerializer.Deserialize<LoginChallengePayload>(bytes, Json);
                if (payload == null
                    || string.IsNullOrWhiteSpace(payload.ClientId) || string.IsNullOrWhiteSpace(payload.RedirectUri)
                    || string.IsNullOrWhiteSpace(payload.ResponseType) || string.IsNullOrWhiteSpace(payload.State)
                    || string.IsNullOrWhiteSpace(payload.CodeChallenge) || string.IsNullOrWhiteSpace(payload.CodeChallengeMethod))
                    return null;
                return payload;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
            {
                // Tampered, expired, protected under another purpose/key ring, or not base64url. Never log the value.
                _logger.LogInformation("login_challenge rejected: {Reason}", ex.GetType().Name);
                return null;
            }
        }
    }
}
