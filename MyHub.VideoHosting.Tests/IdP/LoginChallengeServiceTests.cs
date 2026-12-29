using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // KAN-238 (RR-API-14, design §2.4): the login_challenge service on its own. The chain through the real
    // pipeline is LoginChallengeTests (integration); these call the constructor, Issue and ResolveNextAsync directly.
    public class LoginChallengeServiceTests
    {
        private const string ApiUrl = "https://api.acme.example.com";
        private static readonly Guid ClientGuid = Guid.Parse("6d3f8c62-6a0b-4f43-9d3c-7d1b8c2a1e11");
        private const string RedirectUri = "https://acme.example.com/sign-in-landing";

        private readonly IDataProtectionProvider _keys = new EphemeralDataProtectionProvider();
        private readonly FakeClients _clients = new();

        public LoginChallengeServiceTests()
        {
            _clients.Clients.Add(ClientGuid);
            _clients.Registered.Add((RedirectUri, ClientGuid.ToString()));
        }

        private LoginChallengeService Service(string? apiUrl = ApiUrl, int lifetimeMinutes = 10, IDataProtectionProvider? keys = null)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [AuthOptions.ApiUrlKey] = apiUrl,
            }).Build();
            return new LoginChallengeService(keys ?? _keys, new AuthOptions { LoginChallengeLifetimeMinutes = lifetimeMinutes },
                _clients, config, NullLogger<LoginChallengeService>.Instance);
        }

        private static LoginChallengePayload Payload(string state = "xyz", string? clientId = null, string redirectUri = RedirectUri)
            => new(clientId ?? ClientGuid.ToString(), redirectUri, "code", state, "challenge-abc", "S256");

        private string ProtectRaw(string json, string purpose = LoginChallengeService.Purpose)
        {
            var protector = _keys.CreateProtector(purpose).ToTimeLimitedDataProtector();
            return WebEncoders.Base64UrlEncode(protector.Protect(Encoding.UTF8.GetBytes(json), DateTimeOffset.UtcNow.AddMinutes(5)));
        }

        // ---------------------------------------------------------------- constructor

        [Fact]
        public async Task Ctor_trims_the_configured_api_url_for_the_next_link()
        {
            var service = Service(" https://api.acme.example.com/ ");

            var next = await service.ResolveNextAsync(service.Issue(Payload()));

            Assert.StartsWith("https://api.acme.example.com/auth/authorize?client_id=", next);
        }

        [Fact]
        public async Task Ctor_protects_under_its_own_purpose_so_another_purpose_is_not_accepted()
        {
            var foreign = ProtectRaw(JsonSerializer.Serialize(Payload(), new JsonSerializerOptions(JsonSerializerDefaults.Web)), "Some.Other.Purpose");

            Assert.Null(await Service().ResolveNextAsync(foreign));
        }

        [Fact]
        public async Task Ctor_without_an_api_url_builds_a_root_relative_next_link()
        {
            var service = Service(apiUrl: null);

            var next = await service.ResolveNextAsync(service.Issue(Payload()));

            Assert.StartsWith("/auth/authorize?", next);
        }

        [Fact]
        public async Task Ctor_two_services_over_one_key_ring_accept_each_others_challenges()
        {
            // What a restart looks like: a new instance, same persisted keys.
            var challenge = Service().Issue(Payload());

            Assert.NotNull(await Service().ResolveNextAsync(challenge));
        }

        [Fact]
        public async Task Ctor_a_service_over_another_key_ring_rejects_the_challenge()
        {
            var challenge = Service().Issue(Payload());

            Assert.Null(await Service(keys: new EphemeralDataProtectionProvider()).ResolveNextAsync(challenge));
        }

        [Fact]
        public async Task Ctor_with_a_whitespace_api_url_builds_a_root_relative_next_link()
        {
            var service = Service(apiUrl: "   ");

            var next = await service.ResolveNextAsync(service.Issue(Payload()));

            Assert.StartsWith("/auth/authorize?", next);
        }

        // ---------------------------------------------------------------- Issue

        [Fact]
        public void Issue_returns_a_non_empty_base64url_challenge()
        {
            var challenge = Service().Issue(Payload());

            Assert.Matches("^[A-Za-z0-9_-]+$", challenge);
        }

        [Fact]
        public void Issue_does_not_carry_the_request_in_clear()
        {
            var challenge = Service().Issue(Payload(state: "visible-state-marker"));

            var decoded = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(challenge));
            Assert.DoesNotContain("visible-state-marker", decoded);
            Assert.DoesNotContain(RedirectUri, decoded);
        }

        [Fact]
        public async Task Issue_twice_for_the_same_request_gives_different_challenges_that_both_resolve()
        {
            var service = Service();

            var first = service.Issue(Payload());
            var second = service.Issue(Payload());

            Assert.NotEqual(first, second);
            Assert.Equal(await service.ResolveNextAsync(first), await service.ResolveNextAsync(second));
        }

        [Fact]
        public async Task Issue_with_a_lifetime_already_over_gives_a_challenge_that_resolves_to_null()
        {
            var service = Service(lifetimeMinutes: -1);

            Assert.Null(await service.ResolveNextAsync(service.Issue(Payload())));
        }

        [Fact]
        public async Task Issue_keeps_a_unicode_state_intact()
        {
            var service = Service();

            var next = await service.ResolveNextAsync(service.Issue(Payload(state: "żółw-🎬")));

            Assert.Equal("żółw-🎬", HttpUtility.ParseQueryString(new Uri(next!).Query)["state"]);
        }

        // ---------------------------------------------------------------- ResolveNextAsync

        [Fact]
        public async Task ResolveNextAsync_rebuilds_the_authorize_url_from_the_payload_only()
        {
            var service = Service();

            var next = await service.ResolveNextAsync(service.Issue(Payload()));

            Assert.Equal(ApiUrl + "/auth/authorize?client_id=" + ClientGuid +
                         "&redirect_uri=https%3A%2F%2Facme.example.com%2Fsign-in-landing&response_type=code&state=xyz" +
                         "&code_challenge=challenge-abc&code_challenge_method=S256", next);
        }

        [Fact]
        public async Task ResolveNextAsync_rejects_a_tampered_challenge()
        {
            var challenge = Service().Issue(Payload());
            var chars = challenge.ToCharArray();
            chars[chars.Length / 2] = chars[chars.Length / 2] == 'A' ? 'B' : 'A';

            Assert.Null(await Service().ResolveNextAsync(new string(chars)));
        }

        [Fact]
        public async Task ResolveNextAsync_rejects_a_client_that_no_longer_exists()
        {
            var service = Service();
            var challenge = service.Issue(Payload());
            _clients.Clients.Clear();

            Assert.Null(await service.ResolveNextAsync(challenge));
        }

        [Fact]
        public async Task ResolveNextAsync_rejects_a_redirect_uri_deregistered_after_issuance()
        {
            var service = Service();
            var challenge = service.Issue(Payload());
            _clients.Registered.Clear();

            Assert.Null(await service.ResolveNextAsync(challenge));
        }

        [Fact]
        public async Task ResolveNextAsync_rejects_a_redirect_uri_registered_to_another_client()
        {
            var other = Guid.NewGuid();
            _clients.Clients.Add(other);
            var service = Service();

            Assert.Null(await service.ResolveNextAsync(service.Issue(Payload(clientId: other.ToString()))));
        }

        [Theory]
        [InlineData("00000000-0000-0000-0000-000000000000")]
        [InlineData("not-a-guid")]
        public async Task ResolveNextAsync_rejects_an_empty_or_unparseable_client_id_without_a_lookup(string clientId)
        {
            var service = Service();

            Assert.Null(await service.ResolveNextAsync(service.Issue(Payload(clientId: clientId))));
            Assert.Equal(0, _clients.Lookups);
        }

        [Theory]
        [InlineData("")]
        [InlineData("!!!not base64url!!!")]
        [InlineData("YWJj")]
        public async Task ResolveNextAsync_rejects_input_that_is_not_a_challenge(string input)
            => Assert.Null(await Service().ResolveNextAsync(input));

        [Fact]
        public async Task ResolveNextAsync_rejects_a_genuine_payload_with_a_blank_field()
        {
            var json = JsonSerializer.Serialize(Payload(state: "  "), new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.Null(await Service().ResolveNextAsync(ProtectRaw(json)));
        }

        [Fact]
        public async Task ResolveNextAsync_rejects_a_genuine_json_null_payload()
            => Assert.Null(await Service().ResolveNextAsync(ProtectRaw("null")));

        [Fact]
        public async Task ResolveNextAsync_encodes_each_parameter_on_its_own_so_values_cannot_inject_parameters()
        {
            var service = Service();

            var next = await service.ResolveNextAsync(service.Issue(Payload(state: "a&redirect_uri=https://evil.test")));

            var query = HttpUtility.ParseQueryString(new Uri(next!).Query);
            Assert.Equal(RedirectUri, query["redirect_uri"]);
            Assert.Equal("a&redirect_uri=https://evil.test", query["state"]);
        }

        private sealed class FakeClients : IOAuthClientService
        {
            public readonly HashSet<Guid> Clients = new();
            public readonly HashSet<(string RedirectUri, string ClientId)> Registered = new();
            public int Lookups;

            public Task<OAuthClientDto> FindByClientIdAsync(Guid clientId)
            {
                Lookups++;
                return Task.FromResult(Clients.Contains(clientId)
                    ? new OAuthClientDto(clientId, "secret", RedirectUri, new List<AllowedScopeDto>())
                    : null!);
            }

            public Task<bool> IsRedirectUriPresentInDatabase(string redirectUri)
                => Task.FromResult(Registered.Any(r => r.RedirectUri == redirectUri));

            public Task<bool> WasRedirectUriRegisteredToClient(string redirect_uri, string client_id)
                => Task.FromResult(Registered.Contains((redirect_uri, client_id)));

            public Task<OAuthErrorResponse?> IsCodeWithVerifierValid(string code_verifier, string code, string client_id)
                => throw new NotSupportedException();
        }
    }
}
