using MyHub.VideoHosting.Contracts.Services.IdP;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MyHub.VideoHosting.API.Auth.AccountApi
{
    /// <summary>
    /// KAN-239 (RR-API-17, design §2.2 "Account management"): the <c>/account/manage/*</c> endpoints need the Identity
    /// application cookie (the IdP session, re-synced from <c>stac</c> by <c>/auth/isAuthenticated</c>). Anonymous →
    /// 401 ProblemDetails <c>unauthorized</c>, ALWAYS — never the cookie handler's challenge, which redirects an HTML
    /// navigation. The resolved, server-trusted user id is put in <see cref="HttpContext.Items"/> under
    /// <see cref="UserIdItemKey"/>. Actions marked <c>[AllowAnonymous]</c> are skipped. Runs after
    /// <see cref="RequireSpaOriginAttribute"/>, so a forged request is refused before any authentication work.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
    public sealed class RequireAccountSessionAttribute : Attribute, IAsyncAuthorizationFilter, IOrderedFilter
    {
        public const string UserIdItemKey = "MyHub.AccountApi.UserId";

        public int Order => 0;

        public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
        {
            if (context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any()) return;

            var http = context.HttpContext;
            var userId = await http.RequestServices.GetRequiredService<IAccountManageService>().GetSignedInUserIdAsync();
            if (userId == null)
            {
                context.Result = AccountProblems.Result(http, StatusCodes.Status401Unauthorized, AccountErrorCodes.Unauthorized,
                    "Sign in to manage your account.");
                return;
            }
            http.Items[UserIdItemKey] = userId;
        }
    }
}
