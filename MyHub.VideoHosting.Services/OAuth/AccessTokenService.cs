using MyHub.VideoHosting.Contracts.Repositories.OAuth;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.OAuth
{
    public class AccessTokenService : IAccessTokenService
    {
        private readonly IJWTGenerator _jwtGenerator;

        public AccessTokenService(IJWTGenerator jwtRepository)
        {
            _jwtGenerator = jwtRepository;
        }

        public string GetNewAccessToken(Guid userId, string userEmail, Guid clientId, IConfiguration configuration, string issuer, string userRole)
        {
            var res = _jwtGenerator.GenerateAccessToken(userId, userEmail, clientId, configuration, issuer, userRole);
            return res;
        }

        // GetUserIdFromToken(string) was REMOVED: it derived identity from ReadJwtToken (no signature/
        // issuer/audience/lifetime validation), enabling IDOR. Callers now use the VALIDATED JwtBearer
        // principal (User.FindFirstValue(ClaimTypes.NameIdentifier)). Do not reintroduce token parsing
        // for identity/authorization.
    }
}
