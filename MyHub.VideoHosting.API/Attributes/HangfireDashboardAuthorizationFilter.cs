using MyHub.VideoHosting.Contracts.Authorization;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System;
using System.IdentityModel.Tokens.Jwt;

namespace MyHub.VideoHosting.API.Attributes
{
    public class HangfireDashboardAuthorizationFilter : IDashboardAuthorizationFilter
    {
        // The Hangfire dashboard mounts BEFORE UseAuthentication in the pipeline, so httpContext.User is
        // not populated here — this filter must validate the stac token itself.
        //
        // SECURITY: previously this parsed the cookie with ReadJwtToken (NO signature/issuer/audience/
        // lifetime validation) and trusted a role=admin claim. Anyone could forge an unsigned
        // {role:admin} JWT, set it as the "stac" cookie, and get FULL access to the background-job
        // dashboard (jobs that move money / grant subscriptions). Now the token is fully validated with
        // the same parameters as the API's JwtBearer scheme before the admin role is trusted.
        public bool Authorize(DashboardContext context)
        {
            var httpContext = context.GetHttpContext();

            if (!httpContext.Request.Cookies.TryGetValue("stac", out var stac) || string.IsNullOrWhiteSpace(stac))
                return false;

            var handler = new JwtSecurityTokenHandler();
            if (!handler.CanReadToken(stac))
                return false;

            try
            {
                var jwtOptions = httpContext.RequestServices
                    .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
                    .Get(JwtBearerDefaults.AuthenticationScheme);

                var principal = handler.ValidateToken(stac, jwtOptions.TokenValidationParameters, out _);
                // Canonical admin identity (checks ALL role claims, not an arbitrary FindFirst) — the same
                // RoleClaims used by token minting and /auth/isAuthenticated, so all three agree.
                return RoleClaims.IsAdmin(principal);
            }
            catch
            {
                // Any validation failure (bad signature, wrong issuer/audience, expired, malformed) → deny.
                return false;
            }
        }
    }
}
