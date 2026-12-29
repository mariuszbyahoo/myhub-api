using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-221 (RR-API-01, design F7): the effective "Authenticator" token provider. The end-to-end TOTP and
    /// recovery-code flows are covered by AccountManageTests (enable) and AccountSignInTests (sign in).
    /// </summary>
    [Collection("app")]
    public class AuthenticatorTwoFactorTests
    {
        private readonly AppFixture _app;
        public AuthenticatorTwoFactorTests(AppFixture app) => _app = app;

        [Fact]
        public void Effective_authenticator_provider_is_the_concrete_AuthenticatorTokenProvider()
        {
            // AddDefaultTokenProviders registers its own Configure<IdentityOptions> after the options delegate in
            // DALExtensions, so its mapping is the one that takes effect.
            var options = _app.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;
            Assert.Equal(TokenOptions.DefaultAuthenticatorProvider, options.Tokens.AuthenticatorTokenProvider);
            Assert.Equal(typeof(AuthenticatorTokenProvider<MyHubUser>),
                options.Tokens.ProviderMap[TokenOptions.DefaultAuthenticatorProvider].ProviderType);
        }
    }
}
