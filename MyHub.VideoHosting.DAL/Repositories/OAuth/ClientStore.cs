using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Repositories.OAuth;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace MyHub.VideoHosting.DAL.Repositories.OAuth
{
    public class ClientStore : IClientStore
    {
        private readonly AppDbContext _ctx;

        public ClientStore(AppDbContext ctx)
        {
            _ctx = ctx;
        }
        public async Task<OAuthClientDto> FindByClientIdAsync(Guid clientId)
        {
            var client = await _ctx.OAuthClients
                        .Include(c => c.AllowedScopes)
                        .FirstOrDefaultAsync(c => c.Id.Equals(clientId));
            if (client == null)
            {
                return null;
            }
            else
            {
                var clientDto = new OAuthClientDto(client.Id, client.ClientSecret, client.RedirectUri,
                    client.AllowedScopes.Select(scope => new AllowedScopeDto(scope.Id, scope.Scope, scope.OAuthClientId)).ToList());
                return clientDto;
            }
        }
        public async Task<bool> IsRedirectUriPresentInDatabase(string redirectUri)
        {
            var client = await _ctx.OAuthClients.FirstOrDefaultAsync(c => c.RedirectUri.Equals(redirectUri));
            if (client == null) return false;
            else return true;
        }

        public async Task<OAuthErrorResponse?> IsCodeWithVerifierValid(string code_verifier, string code, string client_id)
        {
            var entry = await _ctx.AuthorizationCodes.Where(c => c.Code.Equals(code)).FirstOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(code_verifier)) return OAuthErrorResponse.InvalidRequest;
            if (entry == null) return OAuthErrorResponse.InvalidGrant; // unknown or already-redeemed code (RFC 6749 §5.2)
            if (!entry.ClientId.Equals(client_id, StringComparison.OrdinalIgnoreCase)) return OAuthErrorResponse.InvalidRequest; // case-insensitive: client_id case must not matter (root cause #1)
            if (entry.Expiration < DateTime.UtcNow) return OAuthErrorResponse.InvalidGrant;

            if (entry.CodeChallengeMethod.ToLower().Equals("s256"))
            {
                using var sha256 = SHA256.Create();
                var codeVerifierBytes = Encoding.UTF8.GetBytes(code_verifier);
                var hashedBytes = sha256.ComputeHash(codeVerifierBytes);
                var hashedBase64Url = Convert.ToBase64String(hashedBytes).Replace('+', '-').Replace('/', '_').Replace("=", "");

                if (!hashedBase64Url.Equals(entry.CodeChallenge))
                {
                    return OAuthErrorResponse.InvalidGrant;
                }
            } // plain method not supported
            else
            {
                return OAuthErrorResponse.InvalidRequest;
            }

            return null;
        }

        public async Task<bool> WasRedirectUriRegisteredToClient(string redirect_uri, string client_id)
        {
            // Match by Guid so client_id CASE never matters — the SPA may send it lower- or upper-cased
            // (root cause #1). Was a case-sensitive c.Id.ToString().Equals(client_id): the uuid renders
            // lowercase, so an uppercase client_id 404'd → 400 "Invalid redirect_uri". Guid.TryParse
            // normalizes case; the == compiles to a proper SQL uuid comparison.
            if (!Guid.TryParse(client_id, out var cid)) return false;
            var entry = await _ctx.OAuthClients.FirstOrDefaultAsync(c => c.Id == cid);
            if (entry == null) return false;
            else if (entry.RedirectUri.Equals(redirect_uri)) return true;
            else return false;
        }
    }
}
