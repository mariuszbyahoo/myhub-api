using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.DeoVR;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests
{
    // DeoVRController called directly (the HTTP boundary is DeoVRTests in the integration suite): the public base URL
    // chosen by the constructor, the launch gate and the HMAC-gated descriptor.
    public class DeoVRControllerTests
    {
        private static readonly Guid Film = Guid.Parse("0b6a3a52-6d8e-4f0c-9a51-2f7e1c3d4b55");
        private static readonly DateTimeOffset ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);

        private readonly FakeDeoVR _deoVR = new();
        private readonly FakeAccess _access = new();
        private readonly Recorder<IFilmsRepository> _films = Recorder<IFilmsRepository>.Create();
        private readonly FakeAuthentication _auth = new();

        public DeoVRControllerTests()
        {
            _films.Returns[nameof(IFilmsRepository.GetVideoMetadata)] = Task.FromResult(new VideoMetadataDto(Film, "VR film", "", "10:00", "thumb", "blob", DateTimeOffset.UtcNow)
            {
                IsPublic = false, IncludedInSubscription = false, FreeForRegistered = true,
            });
        }

        private static IConfiguration Config(string? apiUrl = "https://api.acme.example.com", string? deoVrBase = null)
            => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApiUrl"] = apiUrl,
                ["DeoVR:PublicApiBaseUrl"] = deoVrBase,
            }).Build();

        private DeoVRController Controller(IConfiguration? config = null, string? cookie = null)
        {
            var services = new ServiceCollection().AddSingleton<IAuthenticationService>(_auth).BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = services };
            if (cookie != null) http.Request.Headers.Cookie = cookie;
            return new DeoVRController(_deoVR, _access, _films.Proxy, config ?? Config(), NullLogger<DeoVRController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
        }

        private async Task<DeoVRLaunchDto> LaunchOk(DeoVRController controller)
        {
            _access.Allow = true;
            var ok = Assert.IsType<OkObjectResult>(await controller.GetDeoVRLaunch(Film));
            return Assert.IsType<DeoVRLaunchDto>(ok.Value);
        }

        // ---------------------------------------------------------------- constructor

        [Fact]
        public async Task Ctor_prefers_the_explicit_deovr_base_over_api_url()
        {
            var dto = await LaunchOk(Controller(Config(deoVrBase: "https://vr.acme.example.com")));

            Assert.StartsWith($"https://vr.acme.example.com/api/videos/{Film}/deovr-descriptor?", dto.DeovrJsonUrl);
        }

        [Fact]
        public void Ctor_without_either_base_url_refuses_to_start()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Controller(Config(apiUrl: null)));
            Assert.Contains("DeoVR:PublicApiBaseUrl or ApiUrl", ex.Message);
        }

        [Fact]
        public async Task Ctor_falls_back_to_api_url_and_trims_its_trailing_slash()
        {
            var dto = await LaunchOk(Controller(Config(apiUrl: "https://api.acme.example.com/")));

            Assert.StartsWith($"https://api.acme.example.com/api/videos/{Film}/", dto.DeovrJsonUrl);
        }

        [Fact]
        public async Task Ctor_trims_every_trailing_slash_of_the_override()
        {
            var dto = await LaunchOk(Controller(Config(deoVrBase: "https://vr.acme.example.com///")));

            Assert.StartsWith("https://vr.acme.example.com/api/videos/", dto.DeovrJsonUrl);
        }

        // ---------------------------------------------------------------- GetDeoVRLaunch

        [Fact]
        public async Task Launch_with_a_stac_that_no_longer_authenticates_is_401_so_the_spa_refreshes()
        {
            _access.Allow = false;

            var result = await Controller(cookie: "stac=expired").GetDeoVRLaunch(Film);

            Assert.IsType<UnauthorizedResult>(result);
        }

        [Fact]
        public async Task Launch_allowed_but_without_a_playable_master_is_404()
        {
            _access.Allow = true;
            _deoVR.Descriptor = null;

            var result = Assert.IsType<NotFoundObjectResult>(await Controller().GetDeoVRLaunch(Film));

            Assert.Equal("DeoVR playback not available for this film.", result.Value);
            Assert.Equal(0, _deoVR.TokensIssued);
        }

        [Fact]
        public async Task Launch_carries_the_token_and_the_unix_expiry_and_deep_links_the_same_url()
        {
            var dto = await LaunchOk(Controller());

            Assert.Equal($"https://api.acme.example.com/api/videos/{Film}/deovr-descriptor?token=tok-1&expires=1900000000", dto.DeovrJsonUrl);
            Assert.Equal("deovr://" + dto.DeovrJsonUrl, dto.DeeplinkUrl);
            Assert.Equal(ExpiresAt, dto.ExpiresAt);
        }

        [Fact]
        public async Task Launch_asks_the_resolver_with_the_authenticated_user_and_the_films_flags()
        {
            _auth.UserId = "viewer-7";

            await LaunchOk(Controller());

            Assert.Equal(("viewer-7", Film, false, false, true), _access.LastRequest);
        }

        [Fact]
        public async Task Launch_denied_for_a_signed_in_user_is_403_not_401()
        {
            _auth.UserId = "viewer-7";
            _access.Allow = false;

            var result = Assert.IsType<StatusCodeResult>(await Controller(cookie: "stac=valid").GetDeoVRLaunch(Film));

            Assert.Equal(StatusCodes.Status403Forbidden, result.StatusCode);
        }

        // ---------------------------------------------------------------- GetDeoVRDescriptor

        [Fact]
        public async Task Descriptor_with_a_valid_token_returns_the_descriptor()
        {
            _deoVR.ValidToken = "tok-1";

            var ok = Assert.IsType<OkObjectResult>(await Controller().GetDeoVRDescriptor(Film, "tok-1", 1_900_000_000));

            Assert.Same(_deoVR.Descriptor, ok.Value);
        }

        [Fact]
        public async Task Descriptor_with_a_wrong_token_is_401_and_builds_nothing()
        {
            _deoVR.ValidToken = "tok-1";

            Assert.IsType<UnauthorizedResult>(await Controller().GetDeoVRDescriptor(Film, "tok-2", 1_900_000_000));
            Assert.Equal(0, _deoVR.DescriptorsBuilt);
        }

        [Fact]
        public async Task Descriptor_with_an_empty_token_is_400_without_asking_the_validator()
        {
            Assert.IsType<BadRequestObjectResult>(await Controller().GetDeoVRDescriptor(Film, "", 1_900_000_000));
            Assert.Equal(0, _deoVR.Validations);
        }

        [Fact]
        public async Task Descriptor_with_a_whitespace_token_goes_to_the_validator_and_is_401()
        {
            _deoVR.ValidToken = "tok-1";

            Assert.IsType<UnauthorizedResult>(await Controller().GetDeoVRDescriptor(Film, " ", 1_900_000_000));
            Assert.Equal(1, _deoVR.Validations);
        }

        [Fact]
        public async Task Descriptor_with_a_valid_token_for_a_film_without_a_master_is_404()
        {
            _deoVR.ValidToken = "tok-1";
            _deoVR.Descriptor = null;

            var result = Assert.IsType<NotFoundObjectResult>(await Controller().GetDeoVRDescriptor(Film, "tok-1", 1_900_000_000));

            Assert.Contains(Film.ToString(), (string)result.Value!);
        }

        private sealed class FakeDeoVR : IDeoVRService
        {
            public DeoVRDescriptorDto? Descriptor = new() { Path = "https://media.acme.example.com/videos/j1/master.m3u8" };
            public string ValidToken = "tok-1";
            public int TokensIssued, Validations, DescriptorsBuilt;

            public (string token, DateTimeOffset expiresAt) GenerateLaunchToken(Guid filmId)
            {
                TokensIssued++;
                return ("tok-1", ExpiresAt);
            }

            public bool ValidateLaunchToken(Guid filmId, string token, long expiresUnix)
            {
                Validations++;
                return token == ValidToken;
            }

            public Task<DeoVRDescriptorDto?> BuildDescriptorAsync(Guid filmId)
            {
                DescriptorsBuilt++;
                return Task.FromResult(Descriptor);
            }
        }

        private sealed class FakeAccess : IContentAccessResolver
        {
            public bool Allow;
            public (string? UserId, Guid VideoId, bool IsPublic, bool Included, bool FreeForRegistered) LastRequest;

            public Task<bool> CanAccessVideoAsync(string userId, Guid videoId, bool isPublic, bool includedInSubscription = true, bool freeForRegistered = false)
            {
                LastRequest = (userId, videoId, isPublic, includedInSubscription, freeForRegistered);
                return Task.FromResult(Allow);
            }
        }

        private sealed class FakeAuthentication : IAuthenticationService
        {
            public string? UserId;

            public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
                => Task.FromResult(UserId == null
                    ? AuthenticateResult.NoResult()
                    : AuthenticateResult.Success(new AuthenticationTicket(
                        new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, UserId) }, "Test")), scheme!)));

            public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
            public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
            public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => throw new NotSupportedException();
            public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
        }
    }
}
