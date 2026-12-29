using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Services.IdP;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-239 (RR-API-17): the /account/manage session filter, called directly.
    public class RequireAccountSessionAttributeTests
    {
        private static AuthorizationFilterContext Context(string? signedInUserId, bool allowAnonymous = false, bool registerService = true)
        {
            var services = new ServiceCollection().AddLogging().AddMvcCore().Services;
            if (registerService) services.AddSingleton<IAccountManageService>(new SessionOnly(signedInUserId));
            var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            var action = new ActionDescriptor { EndpointMetadata = new List<object>() };
            if (allowAnonymous) action.EndpointMetadata.Add(new AllowAnonymousAttribute());
            return new AuthorizationFilterContext(new ActionContext(http, new RouteData(), action), new List<IFilterMetadata>());
        }

        [Fact]
        public async Task A_signed_in_user_passes_and_their_id_is_stored_for_the_action()
        {
            var ctx = Context("user-1");

            await new RequireAccountSessionAttribute().OnAuthorizationAsync(ctx);

            Assert.Null(ctx.Result);
            Assert.Equal("user-1", ctx.HttpContext.Items[RequireAccountSessionAttribute.UserIdItemKey]);
        }

        [Fact]
        public async Task Anonymous_is_401_unauthorized_problem_and_no_id_is_stored()
        {
            var ctx = Context(null);

            await new RequireAccountSessionAttribute().OnAuthorizationAsync(ctx);

            var result = Assert.IsType<ObjectResult>(ctx.Result);
            Assert.Equal(StatusCodes.Status401Unauthorized, result.StatusCode);
            Assert.Equal(AccountErrorCodes.Unauthorized, Assert.IsAssignableFrom<ProblemDetails>(result.Value).Extensions[AccountProblems.CodeKey]);
            Assert.False(ctx.HttpContext.Items.ContainsKey(RequireAccountSessionAttribute.UserIdItemKey));
        }

        [Fact]
        public async Task An_allow_anonymous_action_is_skipped_without_resolving_the_session()
        {
            var ctx = Context(null, allowAnonymous: true, registerService: false);

            await new RequireAccountSessionAttribute().OnAuthorizationAsync(ctx);

            Assert.Null(ctx.Result);
            Assert.False(ctx.HttpContext.Items.ContainsKey(RequireAccountSessionAttribute.UserIdItemKey));
        }

        [Fact]
        public async Task A_preset_item_is_overwritten_with_the_server_resolved_id()
        {
            var ctx = Context("user-1");
            ctx.HttpContext.Items[RequireAccountSessionAttribute.UserIdItemKey] = "someone-else";

            await new RequireAccountSessionAttribute().OnAuthorizationAsync(ctx);

            Assert.Equal("user-1", ctx.HttpContext.Items[RequireAccountSessionAttribute.UserIdItemKey]);
        }

        private sealed class SessionOnly : IAccountManageService
        {
            private readonly string? _userId;
            public SessionOnly(string? userId) => _userId = userId;

            public Task<string?> GetSignedInUserIdAsync() => Task.FromResult(_userId);

            public Task<AccountProfileInfo?> GetProfileAsync(string userId) => throw new NotImplementedException();
            public Task<IdentityResult> SetPhoneNumberAsync(string userId, string? phoneNumber) => throw new NotImplementedException();
            public Task<bool> VerifyCurrentPasswordAsync(string userId, string password, string? clientIp) => throw new NotImplementedException();
            public Task<IdentityResult> ChangePasswordAsync(string userId, string currentPassword, string newPassword, string? currentRefreshToken) => throw new NotImplementedException();
            public Task<AccountTwoFactorInfo> GetTwoFactorAsync(string userId) => throw new NotImplementedException();
            public Task<AuthenticatorSetupInfo> GetOrCreateAuthenticatorAsync(string userId, string issuer) => throw new NotImplementedException();
            public Task<AuthenticatorVerification> VerifyAuthenticatorAsync(string userId, string code) => throw new NotImplementedException();
            public Task DisableTwoFactorAsync(string userId) => throw new NotImplementedException();
            public Task ResetAuthenticatorAsync(string userId) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(string userId) => throw new NotImplementedException();
            public Task ForgetBrowserAsync() => throw new NotImplementedException();
            public Task<IdentityResult> ConfirmEmailChangeAsync(string userId, string newEmail, string token) => throw new NotImplementedException();
        }
    }
}
