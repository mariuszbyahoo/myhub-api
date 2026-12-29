using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // KAN-153: GET /Playback/{id} status matrix at the real HTTP boundary, with the REAL JwtBearer handler
    // (same stac-cookie OnMessageReceived hook as Program.cs) so an expired token is rejected by the actual
    // lifetime validation, not by a fake. Access is decided by a stub resolver mirroring the real rule
    // (public => anyone; gated => only identified callers the stub grants) — the resolver itself is
    // covered by EntitlementAccessTests; here we test the controller's 200/401/403/404 mapping.
    public class PlaybackAuthStatusTests : IAsyncLifetime
    {
        private const string Issuer = "https://api.test";
        private const string Audience = "CLIENT";
        private const string EntitledUser = "user-entitled";
        private const string UnentitledUser = "user-unentitled";
        private static readonly SymmetricSecurityKey Key =
            new(Encoding.UTF8.GetBytes("kan-153-test-signing-key-0123456789-abcdefghijklmnop"));

        private static readonly Guid PublicVideo = Guid.Parse("15300000-0000-0000-0000-000000000001");
        private static readonly Guid GatedVideo = Guid.Parse("15300000-0000-0000-0000-000000000002");
        private static readonly Guid NoHlsVideo = Guid.Parse("15300000-0000-0000-0000-000000000003");

        private TestServer _server = null!;
        private HttpClient _client = null!;

        public Task InitializeAsync()
        {
            var dbName = Guid.NewGuid().ToString();
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(PlaybackController).Assembly);
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization();
                    services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
                    services.AddSingleton<IContentAccessResolver>(new StubAccessResolver(EntitledUser));
                    services.AddSingleton<IPlaybackUrlProviderResolver>(new StubUrlProviderResolver());
                    services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                        .AddJwtBearer(o =>
                        {
                            o.TokenValidationParameters = new TokenValidationParameters
                            {
                                ValidateIssuer = true,
                                ValidateAudience = true,
                                ValidateLifetime = true,
                                ValidateIssuerSigningKey = true,
                                ValidIssuer = Issuer,
                                ValidAudience = Audience,
                                IssuerSigningKey = Key,
                                ClockSkew = TimeSpan.Zero,
                            };
                            o.Events = new JwtBearerEvents
                            {
                                OnMessageReceived = ctx =>
                                {
                                    if (ctx.Request.Cookies.ContainsKey("stac"))
                                        ctx.Token = ctx.Request.Cookies["stac"];
                                    return Task.CompletedTask;
                                }
                            };
                        });
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            _server = new TestServer(builder);
            _client = _server.CreateClient();

            using var scope = _server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(Video(PublicVideo, isPublic: true, hls: true));
            db.VideosMetadata.Add(Video(GatedVideo, isPublic: false, hls: true));
            db.VideosMetadata.Add(Video(NoHlsVideo, isPublic: false, hls: false));
            db.SaveChanges();
            return Task.CompletedTask;
        }

        public Task DisposeAsync() { _client?.Dispose(); _server?.Dispose(); return Task.CompletedTask; }

        private static VideoMetadata Video(Guid id, bool isPublic, bool hls) => new()
        {
            Id = id, Name = "v" + id, Description = "", Length = "", ThumbnailName = id + ".jpg",
            BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow, IsPublic = isPublic,
            HlsMasterPlaylistPath = hls ? $"videos/{id}/master.m3u8" : null,
        };

        private static string Token(string userId, bool expired)
        {
            var now = DateTime.UtcNow;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = Audience,
                Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId) }),
                IssuedAt = expired ? now.AddHours(-2) : now,
                NotBefore = expired ? now.AddHours(-2) : now,
                Expires = expired ? now.AddHours(-1) : now.AddHours(1),
                SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
            });
        }

        private Task<HttpResponseMessage> Get(Guid videoId, string? stac = null, string? bearer = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"/Playback/{videoId}");
            if (stac != null) req.Headers.Add("Cookie", $"stac={stac}");
            if (bearer != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return _client.SendAsync(req);
        }

        private static string Challenge(HttpResponseMessage res) =>
            string.Join(", ", res.Headers.WwwAuthenticate.Select(h => h.ToString()));

        [Fact]
        public async Task Anonymous_on_public_is_200()
        {
            var res = await Get(PublicVideo);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        [Fact]
        public async Task Anonymous_on_gated_is_401_with_a_bare_bearer_challenge()
        {
            // The KAN-153 regression: no stac cookie at all (it expired with the JWT) used to be a 403.
            var res = await Get(GatedVideo);
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Equal("Bearer", Challenge(res));
        }

        [Fact]
        public async Task Expired_stac_cookie_on_gated_is_401_invalid_token()
        {
            var res = await Get(GatedVideo, stac: Token(EntitledUser, expired: true));
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Equal("Bearer error=\"invalid_token\"", Challenge(res));
        }

        [Fact]
        public async Task Expired_authorization_header_on_gated_is_401_invalid_token()
        {
            var res = await Get(GatedVideo, bearer: Token(EntitledUser, expired: true));
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Equal("Bearer error=\"invalid_token\"", Challenge(res));
        }

        [Fact]
        public async Task Valid_token_without_access_is_403_without_a_challenge()
        {
            var res = await Get(GatedVideo, stac: Token(UnentitledUser, expired: false));
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Empty(res.Headers.WwwAuthenticate);
        }

        [Fact]
        public async Task Valid_token_with_access_is_200()
        {
            var res = await Get(GatedVideo, stac: Token(EntitledUser, expired: false));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("master.m3u8", await res.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task Expired_token_on_public_is_still_200()
        {
            var res = await Get(PublicVideo, stac: Token(EntitledUser, expired: true));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        [Fact]
        public async Task Unknown_video_is_404_even_when_anonymous()
        {
            var res = await Get(Guid.NewGuid());
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        [Fact]
        public async Task Video_without_hls_is_404_even_when_anonymous()
        {
            var res = await Get(NoHlsVideo);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        // Mirrors ContentAccessResolver's shape: public => anyone; otherwise only identified callers, and
        // of those only the ones granted access.
        private sealed class StubAccessResolver : IContentAccessResolver
        {
            private readonly HashSet<string> _granted;
            public StubAccessResolver(params string[] granted) => _granted = new HashSet<string>(granted);

            public Task<bool> CanAccessVideoAsync(string userId, Guid videoId, bool isPublic, bool includedInSubscription = true, bool freeForRegistered = false)
                => Task.FromResult(isPublic || (!string.IsNullOrWhiteSpace(userId) && _granted.Contains(userId)));
        }

        private sealed class StubUrlProviderResolver : IPlaybackUrlProviderResolver
        {
            public IPlaybackUrlProvider Resolve(VideoFormat format) => new StubUrlProvider();
        }

        private sealed class StubUrlProvider : IPlaybackUrlProvider
        {
            public VideoFormat Format => VideoFormat.TwoD;
            public PlaybackUrl CreatePlaybackUrl(string masterPlaylistStoragePath) =>
                new("https://media.test/" + masterPlaylistStoragePath, DateTimeOffset.UtcNow.AddMinutes(5));
        }
    }
}
