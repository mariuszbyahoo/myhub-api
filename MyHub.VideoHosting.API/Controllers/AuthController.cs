using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Repositories.OAuth;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.API.Helpers;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services.OAuth;

namespace MyHub.VideoHosting.API.Controllers
{
    [Route("[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private readonly IOAuthClientService _oAuthClientService;
        private readonly IAuthorizationCodeService _codesService;
        private readonly ILogger<AuthController> _logger;
        private readonly IConfiguration _configuration;
        private readonly IAccessTokenService _accessTokenService;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IRefreshTokenService _refreshTokenSrv;
        private readonly IMyHubSignInManager _signInManager;
        private readonly IMyHubUserManager _userManager;

        public const string CacheControlHeader = "no-store";
        public const string RefreshTokenGrantType = "refresh_token";
        public const string AuthorizationCodeGrantType = "authorization_code";
        public const string UnsupportedGrantType = "unsupported_grant_type";
        public const string ServerError = "server_error";
        private readonly SymmetricSecurityKey _jwtSigningKey;
        private readonly string _apiUrl;

        public AuthController(IOAuthClientService oAuthClientService, IAuthorizationCodeService codesService, IAccessTokenService accessTokenService,
            ILogger<AuthController> logger, IConfiguration configuration, IHttpContextAccessor httpContextAccessor,
            IRefreshTokenService refreshTokenSrv, IMyHubSignInManager signInManager,
            IMyHubUserManager userManager)
        {
            _oAuthClientService = oAuthClientService;
            _codesService = codesService;
            _logger = logger;
            _configuration = configuration;
            _accessTokenService = accessTokenService;
            _httpContextAccessor = httpContextAccessor;
            _refreshTokenSrv = refreshTokenSrv;
            _signInManager = signInManager;
            _userManager = userManager;
            // Same validated read as Program.cs / JwtGenerator — see JwtSigningKey.
            _jwtSigningKey = JwtSigningKey.Create(_configuration);
            _apiUrl = _configuration.GetValue<string>("ApiUrl");
        }

        /// <summary>
        /// Session probe: validates the stac cookie and reports who is signed in. It never refreshes, rotates
        /// or deletes the refresh token (KAN-151). Missing or expired stac → 200 {isAuthenticated:false};
        /// a tampered/foreign stac (bad signature, issuer or audience) → cookies cleared + 401.
        /// On success it re-syncs the Identity application cookie to the stac user (needed by the
        /// cookie-scheme paths: /auth/authorize SSO and the /account API).
        /// </summary>
        /// <param name="clientId"></param>
        /// <returns></returns>
        [HttpGet("isAuthenticated")]
        public async Task<IActionResult> CheckAuthentication(string clientId)
        {
            var stac = Request.Cookies["stac"];
            string userEmail = null;
            string userRole = null;
            string[] stacRoles = Array.Empty<string>();

            var tokenHandler = new JwtSecurityTokenHandler();

            var validationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = _apiUrl,
                // Case-INSENSITIVE audience match: the stac's aud is the client id UPPERCASED (JwtGenerator),
                // while the SPA may send it lower-cased. Comparing case-insensitively means client_id case
                // never matters (root cause #1 — the CLIENT_ID case contradiction). Normalized identically in
                // Program.cs (JwtBearer) and ClientStore (authorize lookup) so ALL paths agree.
                AudienceValidator = (audiences, token, parameters) =>
                    audiences != null && audiences.Any(a => string.Equals(a, clientId, StringComparison.OrdinalIgnoreCase)),
                IssuerSigningKey = _jwtSigningKey,
            }; // HACK: hardcoded values above prohibits usage of any other external IdPs 

            if (tokenHandler.CanReadToken(stac))
            {
                try
                {
                    var claimsPrincipal = tokenHandler.ValidateToken(stac, validationParameters, out _);
                    userEmail = claimsPrincipal.Claims.FirstOrDefault(c => c.Type.Equals(ClaimTypes.Email))?.Value;
                    userRole = RoleClaims.CanonicalRole(claimsPrincipal);
                    stacRoles = RoleClaims.AllRoles(claimsPrincipal);
                }
                catch (SecurityTokenExpiredException)
                {
                    // KAN-151: an EXPIRED stac is not a tampered one. The probe reports "not authenticated" and
                    // touches nothing — no inline refresh, no cookie deletion. The client refreshes explicitly via
                    // POST /auth/token grant_type=refresh_token (RFC 6749 §6) while its ltrt is still valid.
                    return Ok(new { isAuthenticated = false });
                }
                catch (SecurityTokenException ex)
                {
                    // Any token-validation failure (invalid signature / audience / issuer / malformed) is a
                    // TOKEN problem, not a server error. Return 401 (clean unauthenticated) so the SPA shows
                    // logged-out and can re-auth — never a 500 that silently breaks re-hydration on load.
                    // (Was uncaught → 500, which broke checkAuthentication on every full-load entry.)
                    _logger.LogWarning($"stac validation failed on /auth/isAuthenticated: {ex.GetType().Name}");
                    Response.Cookies.Delete("stac");
                    Response.Cookies.Delete("ltrt");
                    return Unauthorized(new { isAuthenticated = false });
                }
            }

            if (!string.IsNullOrEmpty(userEmail) && !string.IsNullOrEmpty(userRole))
            {
                // Re-sync the Identity application cookie to the CURRENT stac user on every call — NOT only
                // when no cookie exists. Otherwise a stale cookie for a previous user (A) survives a stac
                // switch to user B: cookie-scheme paths (/auth/authorize SSO, the /account API) keep
                // acting as A while stac-scheme paths act as B (the account-divergence bug — F2). The stac
                // was validated above, so the cookie is always re-derived from a valid stac.
                var user = await _userManager.FindByEmailAsync(userEmail);
                if (user != null)
                {
                    await _signInManager.SignInAsync(user, false);
                }
                // userRole keeps its single canonical meaning (admin wins, else the subscription role) for every
                // existing consumer; `roles` lists every role the stac carries (e.g. ["subscriber","creator"]).
                return Ok(new { isAuthenticated = true, email = userEmail, userRole = userRole, roles = stacRoles });
            }
            else
            {
                // KAN-151: missing / unreadable stac (or a valid one without email/role) → report "not
                // authenticated" WITHOUT deleting any cookie. The stac cookie expires with the JWT (1 h), so a
                // missing stac is the normal state after an hour; deleting ltrt here threw away the 8 h refresh
                // window and silently logged every user out.
                return Ok(new { isAuthenticated = false });
            }
        }


        [HttpGet("authorize")]
        [EnableRateLimiting(RateLimitingExtensions.AuthAuthorize)]
        public async Task<IActionResult> Authorize([FromQuery]string? client_id, [FromQuery] string? redirect_uri,
            [FromQuery] string? response_type, [FromQuery] string? state,
            [FromQuery] string? code_challenge, [FromQuery] string? code_challenge_method,
            [FromServices] MyHub.VideoHosting.API.Auth.AuthOptions authOptions,
            [FromServices] MyHub.VideoHosting.API.Auth.ILoginChallengeService loginChallenges)
        {
            try
            {
                HttpContext.Response.Headers["Cache-Control"] = "no-store";
                var validationResult = await ValidateAuthRequestParameters(redirect_uri, client_id, state, response_type, code_challenge, code_challenge_method);
                if (validationResult != null)
                {
                    return validationResult;
                }

                if (!User.Identity.IsAuthenticated)
                {
                    // KAN-238 (RR-API-14, design §2.4): the already-validated request travels to the SPA login as an
                    // opaque, time-limited login_challenge. After sign-in the API rebuilds the authorize URL from it
                    // (POST /account/login* -> next); the SPA never supplies a URL.
                    var challenge = loginChallenges.Issue(new MyHub.VideoHosting.API.Auth.LoginChallengePayload(
                        client_id!, redirect_uri!, response_type!, state!, code_challenge!, code_challenge_method!));
                    return Redirect($"{authOptions.SpaBaseUrl}{authOptions.SpaLoginPath}" +
                                    QueryString.Create("login_challenge", challenge).ToUriComponent());
                }

                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                var authorizationCode = await _codesService.GenerateAuthorizationCode(client_id, userId, redirect_uri, code_challenge, code_challenge_method);

                var redirectUriBuilder = new UriBuilder(redirect_uri);
                var queryParameters = HttpUtility.ParseQueryString(redirectUriBuilder.Query);
                queryParameters["code"] = authorizationCode;
                queryParameters["state"] = state;
                redirectUriBuilder.Query = queryParameters.ToString();

                return Redirect(redirectUriBuilder.ToString());
            }
            catch(Exception ex)
            {
                _logger.LogError(ex, $"Unexpected exception when ran Authenticate call with params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}, {nameof(response_type)}: {response_type}, {nameof(state)}: {state}, {nameof(code_challenge_method)}: {code_challenge_method}");
                return StatusCode(StatusCodes.Status500InternalServerError, "Unexpected error occured, try again later or if the issue persists, contact support");
            }
        }

        // Login CSRF: the refresh grant is authenticated by the ltrt cookie alone and both grants set cookies. The body
        // stays form-urlencoded (RFC 6749 §4.1.3), so only the Origin is checked, and always: the SPA is the one client.
        [HttpPost("token")]
        [MyHub.VideoHosting.API.Auth.AccountApi.RequireSpaOrigin(OriginOnly = true)]
        [EnableRateLimiting(RateLimitingExtensions.AuthToken)]
        public async Task<IActionResult> Token([FromForm] string? grant_type, [FromForm] string? code, [FromForm] string? redirect_uri, [FromForm] string? client_id, [FromForm] string? code_verifier)
        {
            try
            {
                HttpContext.Response.Headers["Cache-Control"] = CacheControlHeader;

                switch (grant_type)
                {
                    case RefreshTokenGrantType:
                        return await HandleRefreshTokenGrant(client_id);

                    case AuthorizationCodeGrantType:
                        return await HandleAuthorizationCodeGrant(code, redirect_uri, client_id, code_verifier, grant_type);

                    default:
                        return GenerateBadRequest(UnsupportedGrantType);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Unexpected exception when ran Token call with params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}, {nameof(grant_type)}: {grant_type}, code_fingerprint: {CodeFingerprint(code)}, ex: {ex.Message}, stackTrace: {ex.StackTrace}, source: {ex.Source}, innerException: {ex.InnerException}");
                return RedirectToError(redirect_uri, ServerError);
            }
        }

        /// <summary>
        /// Logs user out and revokes the refreshToken (shared IAccountLogoutService, KAN-235).
        /// </summary>
        /// <returns>200 with an empty body; the client navigates on its own.</returns>
        [HttpPost]
        [Route("logout")]
        // RR-API-11: cookie-authenticated state change -> the same CSRF layers as /account (Origin in ClientUrl,
        // X-CSRF: 1, JSON-only body).
        [MyHub.VideoHosting.API.Auth.AccountApi.RequireSpaOrigin]
        [Consumes("application/json")]
        public async Task<IActionResult> Logout(
            [FromServices] MyHub.VideoHosting.API.Auth.IAccountLogoutService logoutService)
        {
            // KAN-235: one logout implementation shared with POST /account/logout.
            await logoutService.LogoutAsync(HttpContext);
            return Ok();
        }

        private async Task<IActionResult> HandleAuthorizationCodeGrant(string? code, string? redirect_uri, string? client_id, string? code_verifier, string grant_type)
        {
            var clientIdRedirectUrlErrorResponse = await ValidateRedirectUriAndClientId(redirect_uri, client_id, false);
            if (clientIdRedirectUrlErrorResponse != null)
            {
                return clientIdRedirectUrlErrorResponse;
            }
            var codeAndCodeVerifierErrorResponse = await ValidateCodeAndCodeVerifier(code, code_verifier, client_id);
            if (codeAndCodeVerifierErrorResponse != null)
            {
                return codeAndCodeVerifierErrorResponse;
            }

            var request = _httpContextAccessor.HttpContext.Request;
            var baseUrl = $"{request.Scheme}://{request.Host}{request.PathBase}";
            var extractedUser = await _codesService.GetUserByAuthCodeAsync(code);

            // Single-use (RFC 6749 §4.1.2): consume the code before minting anything. Only the request whose
            // delete affects the row proceeds; a replay or the loser of a concurrent exchange gets invalid_grant.
            if (!await _codesService.RedeemAuthorizationCodeAsync(code))
            {
                _logger.LogWarning($"Authorization code already redeemed or expired, rejected with invalid_grant: {nameof(client_id)}: {client_id}, code_fingerprint: {CodeFingerprint(code)}");
                return GenerateBadRequest("invalid_grant");
            }

            if (IsAdminRole(extractedUser.Role))
                extractedUser.Role = RoleNames.Admin; // emit a clean single role so downstream role checks are unambiguous
            else
                extractedUser = await CheckSubscriptionStatus(extractedUser);

            if (extractedUser == null)
            {
                _logger.LogError($"Codes repo returned null for GetUserByAuthCodeAsync when invoked inside Token action with params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}, {nameof(grant_type)}: {grant_type}, code_fingerprint: {CodeFingerprint(code)}");
                return GenerateBadRequest("server_error");
            }

            var accessToken = _accessTokenService.GetNewAccessToken(extractedUser.Id, extractedUser.UserEmail, Guid.Parse(client_id), _configuration, baseUrl, extractedUser.Role);
            var refreshToken = await _refreshTokenSrv.GetNewRefreshToken(extractedUser.Id);
            var accessTokenCookieOptions = ReturnAuthCookieOptions(1);
            _httpContextAccessor.HttpContext.Response.Cookies.Append("stac", accessToken, accessTokenCookieOptions);

            var refreshTokenCookieOptions = ReturnAuthCookieOptions(8);
            _httpContextAccessor.HttpContext.Response.Cookies.Append("ltrt", refreshToken.Token, refreshTokenCookieOptions);

            var response = Ok(new
            {
                access_token = accessToken,
                token_type = "Bearer",
                expires_in = 3600
            });
            return response;

        }

        private async Task<IActionResult> HandleRefreshTokenGrant(string? client_id)
        {
            var clientIdRedirectUrlErrorResponse = await ValidateClientId(client_id);
            if (clientIdRedirectUrlErrorResponse != null)
            {
                return clientIdRedirectUrlErrorResponse;
            }

            var refreshToken = Request.Cookies["ltrt"];
            if (!string.IsNullOrWhiteSpace(refreshToken))
            {
                // KAN-152: per-token rotation inside the token's family (RFC 9700 §4.14.2).
                var rotation = await _refreshTokenSrv.RotateRefreshToken(refreshToken);
                if (rotation.Outcome == RefreshTokenRotationOutcome.ReuseDetected)
                {
                    _logger.LogWarning($"Refresh token reuse detected (already rotated or revoked); the token family was revoked. {nameof(client_id)}: {client_id}, token_fingerprint: {CodeFingerprint(refreshToken)}");
                    return GenerateBadRequest("invalid_grant");
                }
                if (rotation.Outcome != RefreshTokenRotationOutcome.Rotated || rotation.Successor == null)
                {
                    return BadRequest("invalid refresh_token");
                }
                var newRefreshToken = rotation.Successor;

                var user = await _refreshTokenSrv.GetUserByRefreshToken(newRefreshToken.Token);

                if (user == null)
                {
                    return BadRequest("invalid refresh_token");
                }
                if (IsAdminRole(user.Role))
                    user.Role = RoleNames.Admin; // emit a clean single role so downstream role checks are unambiguous
                else
                    user = await CheckSubscriptionStatus(user);

                var request = _httpContextAccessor.HttpContext.Request;
                var baseUrl = $"{request.Scheme}://{request.Host}{request.PathBase}";

                var newAccessToken = _accessTokenService.GetNewAccessToken(user.Id, user.UserEmail, Guid.Parse(client_id), _configuration, baseUrl, user.Role);

                var accessTokenCookieOptions = ReturnAuthCookieOptions(1);
                _httpContextAccessor.HttpContext.Response.Cookies.Append("stac", newAccessToken, accessTokenCookieOptions);

                // The successor keeps the family's absolute expiry (no sliding), so the cookie does too.
                var refreshTokenCookieOptions = ReturnAuthCookieOptions(1);
                refreshTokenCookieOptions.Expires = new DateTimeOffset(DateTime.SpecifyKind(newRefreshToken.ExpirationDate, DateTimeKind.Utc));
                _httpContextAccessor.HttpContext.Response.Cookies.Append("ltrt", newRefreshToken.Token, refreshTokenCookieOptions);

                var response = Ok(new
                {
                    access_token = newAccessToken,
                    token_type = "Bearer",
                    expires_in = 3600 
                });
                return response;
            }
            return BadRequest("invalid refresh_token");
        }

        // Admin authority must survive a comma-joined multi-role string (e.g. "nonsubscriber,admin") and
        // any case — an exact .Equals("admin") silently drops such an admin to non-admin, after which
        // CheckSubscriptionStatus overwrites their role to "nonsubscriber" and every downstream gate
        // (playback, Hangfire, the SPA banner) treats the admin as a prospect. Membership test, not equality.
        private static bool IsAdminRole(string? role) => RoleClaims.ContainsAdmin(role);

        // Never log the authorization code, code_verifier or code_challenge (p0-auth-code-single-use-spec §2.8).
        // The first 8 hex chars of SHA256(code) correlate log lines for one exchange without revealing the code.
        public static string CodeFingerprint(string? code) =>
            string.IsNullOrEmpty(code) ? "-" :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)))[..8];

        private async Task<MyHubUserDto> CheckSubscriptionStatus(MyHubUserDto user)
        {
            // The creator role is orthogonal to the subscription tier: read it from the user's role string BEFORE
            // the tier rewrite below replaces it, and append it after, so the stac carries both claims.
            var isCreator = RoleClaims.ContainsRole(user.Role, RoleNames.Creator);
            user = await ApplySubscriptionRole(user);
            if (isCreator) user.Role = $"{user.Role},{RoleNames.Creator}";
            return user;
        }

        private async Task<MyHubUserDto> ApplySubscriptionRole(MyHubUserDto user)
        {
            if (SubscriptionPolicy.HasActiveSubscription(user.SubscriptionStartDateUTC, user.SubscriptionEndDateUTC, DateTime.UtcNow)) // HACK: Stripe has 1,5 hr delay between subscription end date and this.
            {
                await _userManager.AddToRoleAsync(user, RoleNames.Subscriber);
                await _userManager.RemoveFromRoleAsync(user, RoleNames.NonSubscriber);
                user.Role = RoleNames.Subscriber;
            }
            else
            {
                await _userManager.RemoveFromRoleAsync(user, RoleNames.Subscriber);
                await _userManager.AddToRoleAsync(user, RoleNames.NonSubscriber);
                user.Role = RoleNames.NonSubscriber;
            }
            return user;
        }

        private async Task<IActionResult?> ValidateCodeAndCodeVerifier(string code, string code_verifier, string client_id)
        {
            var verificationResponse = await _oAuthClientService.IsCodeWithVerifierValid(code_verifier, code, client_id);
            switch (verificationResponse)
            {
                case OAuthErrorResponse.InvalidRequest:
                    return GenerateBadRequest("invalid_request");
                case OAuthErrorResponse.InvalidGrant:
                    return GenerateBadRequest("invalid_grant");
                case null: // positive route
                    return null;
                default: 
                    _logger.LogError($"Unexpected OAuth error response {verificationResponse} with params: {nameof(client_id)}: {client_id}, code_fingerprint: {CodeFingerprint(code)}");
                    return GenerateBadRequest("server_error");

            }
        }

        private async Task<IActionResult?> ValidateAuthRequestParameters(string redirect_uri, string client_id, string state, string response_type, string code_challenge, string code_challenge_method)
        {
            var clientIdRedirectUrlErrorResponse = await ValidateRedirectUriAndClientId(redirect_uri, client_id, true, state);
            if (clientIdRedirectUrlErrorResponse != null)
            {
                return clientIdRedirectUrlErrorResponse;
            }
            if (string.IsNullOrWhiteSpace(response_type)) return RedirectToError(redirect_uri, "unsupported_response_type", state);
            if (string.IsNullOrWhiteSpace(state)) return RedirectToError(redirect_uri, "invalid_request", state);
            if (string.IsNullOrWhiteSpace(code_challenge)) return RedirectToError(redirect_uri, "invalid_request", state); 
            if (string.IsNullOrWhiteSpace(code_challenge_method)) return RedirectToError(redirect_uri, "invalid_request", state);
            // RFC 7636 section 4.4.1: only S256 is supported (the name is case-sensitive); anything else is invalid_request.
            if (!string.Equals(code_challenge_method, "S256", StringComparison.Ordinal)) return RedirectToError(redirect_uri, "invalid_request", state);
            if (!response_type.Equals("code")) return RedirectToError(redirect_uri, "invalid_request", state);

            // all good
            return null;
        }
        private async Task<IActionResult?> ValidateClientId(string client_id)
        {
            var clientIdError = await ValidateClientIdInternal(client_id);
            if (clientIdError != null && clientIdError.HasValue)
            {
                var errorResponse = string.Empty;
                switch (clientIdError.Value)
                {
                    case OAuthErrorResponse.InvalidRequest:
                        _logger.LogDebug($"Received invalid request with params: {nameof(client_id)}: {client_id}");
                        errorResponse = "invalid_request";
                        return GenerateBadRequest(errorResponse);
                    case OAuthErrorResponse.UnauthorisedClient:
                        _logger.LogDebug($"Received invalid request with an unauthorised client, and params: {nameof(client_id)}: {client_id}");
                        errorResponse = "unauthorised_client";
                        return GenerateBadRequest(errorResponse);
                    default:
                        _logger.LogError($"Unexpected OAuth error response with params: {nameof(client_id)}: {client_id}", clientIdError.Value);
                        errorResponse = "server_error";
                        return GenerateBadRequest(errorResponse);
                }
            }

            // all good, no errors to return 
            return null;
        }
        private async Task<IActionResult?> ValidateRedirectUriAndClientId(
            string redirect_uri, string client_id, bool redirectsErrorsToClientApp = true ,string state = "")
        {
            var redirectUriError = await ValidateRedirectUriInternal(redirect_uri);
            if (redirectUriError != null && redirectUriError.HasValue)
            {
                var errorResponse = string.Empty;
                switch (redirectUriError.Value)
                {
                    case OAuthErrorResponse.InvalidRedirectUri:
                        _logger.LogDebug($"Received invalid request with an invalid redirect_uri, and params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}");
                        return GenerateBadRequest("Invalid redirect_uri");
                    case OAuthErrorResponse.InvalidRequest:
                        _logger.LogDebug($"Received invalid request with params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}");
                        errorResponse = "invalid_request";
                        if (redirectsErrorsToClientApp) return RedirectToError(redirect_uri, errorResponse, state);
                        else return GenerateBadRequest(errorResponse);
                    default:
                        _logger.LogError($"Unexpected OAuth error response with params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}", redirectUriError.Value);
                        errorResponse = "server_error";
                        if (redirectsErrorsToClientApp)
                        {
                            return RedirectToError(redirect_uri, errorResponse, state);
                        }
                        else 
                        {
                            return GenerateBadRequest(errorResponse);
                        }
                }
            }
            var clientIdError = await ValidateClientIdInternal(client_id);
            if (clientIdError != null && clientIdError.HasValue)
            {
                var errorResponse = string.Empty;
                switch (clientIdError.Value)
                {
                    case OAuthErrorResponse.InvalidRequest:
                        _logger.LogDebug($"Received invalid request with params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}");
                        errorResponse = "invalid_request";
                        return GenerateBadRequest(errorResponse);
                    case OAuthErrorResponse.UnauthorisedClient:
                        _logger.LogDebug($"Received invalid request with an unauthorised client, and params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}");
                        errorResponse = "unauthorised_client";
                        return GenerateBadRequest(errorResponse);
                    default:
                        _logger.LogError($"Unexpected OAuth error response with params: {nameof(client_id)}: {client_id}, {nameof(redirect_uri)}: {redirect_uri}", clientIdError.Value);
                        errorResponse = "server_error";
                        return GenerateBadRequest(errorResponse);
                }
            }

            if (await _oAuthClientService.WasRedirectUriRegisteredToClient(redirect_uri, client_id))
            {
                // all good, no errors to return 
                return null;
            }
            else return GenerateBadRequest("Invalid redirect_uri");
        }
        private async Task<OAuthErrorResponse?> ValidateClientIdInternal(string inputClientId)
        {
            Guid clientId;
            var parsedSuccessfully = Guid.TryParse(inputClientId, out clientId);
            if (string.IsNullOrWhiteSpace(inputClientId) || !parsedSuccessfully)
            {
                return OAuthErrorResponse.InvalidRequest;
            }
            if (parsedSuccessfully && Guid.Empty != clientId)
            {
                var lookup = await _oAuthClientService.FindByClientIdAsync(clientId);
                if (lookup == null) return OAuthErrorResponse.UnauthorisedClient;
            }
            return null;
        }
        private async Task<OAuthErrorResponse?> ValidateRedirectUriInternal(string inputRedirectUri)
        {
            if (!string.IsNullOrWhiteSpace(inputRedirectUri) && await _oAuthClientService.IsRedirectUriPresentInDatabase(inputRedirectUri))
            {
                return null;
            }

            return OAuthErrorResponse.InvalidRedirectUri;
        }
        private IActionResult RedirectToError(string redirectUri, string error, string state = "", string errorDescription = "")
        {
            var uriBuilder = new UriBuilder(redirectUri);
            var queryParameters = HttpUtility.ParseQueryString(uriBuilder.Query);

            queryParameters["error"] = error;
            if (!string.IsNullOrWhiteSpace(errorDescription))
            {
                queryParameters["error_description"] = errorDescription;
            }
            if (!string.IsNullOrWhiteSpace(state))
            {
                queryParameters["state"] = state;
            }
            uriBuilder.Query = queryParameters.ToString();

            return Redirect(uriBuilder.ToString());
        }

        private IActionResult GenerateBadRequest(string error)
        {
            var errorResponse = new Dictionary<string, string> { { "error", error } };

            HttpContext.Response.Headers["Cache-Control"] = "no-store";

            return BadRequest(errorResponse);
        }

        private CookieOptions ReturnAuthCookieOptions(double hoursToExpire)
        {
            var options = MyHub.VideoHosting.API.Auth.TokenCookies.Options();
            options.Expires = DateTime.UtcNow.AddHours(hoursToExpire);
            return options;
        }

    }
}
