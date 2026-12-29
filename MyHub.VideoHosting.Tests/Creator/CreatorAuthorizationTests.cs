using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MyHub.VideoHosting.Tests.Creator
{
    // The creator role's authorization matrix at the REAL HTTP boundary: the production [Authorize] attributes,
    // the production CanManageFilm registration (AddFilmManagementAuthorization) and the real controllers, with
    // the data layer faked. Every rule in the design has a row here:
    //   creator: CRUD on OWN films; 403 { code: not_owner } on another creator's film and on unowned
    //            (admin-managed) films; 404 only for ids that do not exist;
    //   creator: Free/Subscribe only, never a price (403 creator_price_forbidden);
    //   creator revoked in the store (claim still present) -> 403 immediately;
    //   creator on every admin area -> 403; subscriber/nonsubscriber unchanged (403); anonymous 401;
    //   admin: unchanged — any film, any state.
    public class CreatorAuthorizationTests
    {
        private const string CreatorA = "aaaaaaaa-0000-0000-0000-00000000000a";
        private const string CreatorB = "bbbbbbbb-0000-0000-0000-00000000000b";
        private const string AdminId = "cccccccc-0000-0000-0000-00000000000c";
        private static readonly Guid FilmOfA = Guid.Parse("10000000-0000-0000-0000-00000000000a");
        private static readonly Guid FilmOfB = Guid.Parse("20000000-0000-0000-0000-00000000000b");
        private static readonly Guid UnownedFilm = Guid.Parse("30000000-0000-0000-0000-000000000000");
        private static readonly Guid PricedFilmOfA = Guid.Parse("40000000-0000-0000-0000-00000000000a");

        public enum As { Anonymous, NonSubscriber, Subscriber, CreatorA, CreatorAWithSubscription, CreatorB, Admin }

        private sealed class Hosted : IDisposable
        {
            public TestServer Server = null!;
            public HttpClient Client = null!;
            public FakeCreatorRepository Creators = null!;
            public RecordingFilmService Films = null!;
            public RecordingAccessService Access = null!;
            public void Dispose() { Client.Dispose(); Server.Dispose(); }
        }

        private static Hosted Host(As identity)
        {
            var h = new Hosted
            {
                Creators = new FakeCreatorRepository(),
                Films = new RecordingFilmService(),
                Access = new RecordingAccessService(),
            };
            h.Creators.Owners[FilmOfA] = CreatorA;
            h.Creators.Owners[PricedFilmOfA] = CreatorA;
            h.Creators.Owners[FilmOfB] = CreatorB;
            h.Creators.Owners[UnownedFilm] = null;
            h.Creators.Creators.Add(CreatorA);
            h.Creators.Creators.Add(CreatorB);
            foreach (var u in new[] { CreatorA, CreatorB, AdminId }) h.Creators.Users.Add(u);

            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(BlobsController).Assembly);
                    services.AddSingleton<ICreatorRepository>(h.Creators);
                    services.AddSingleton<IFilmService>(h.Films);
                    services.AddSingleton<IAccessService>(h.Access);
                    services.AddSingleton<IFilmsRepository>(new PricedFilmsRepository(PricedFilmOfA));
                    services.AddSingleton(new R2Options { PublicBaseUrl = "https://media.test" });
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o => o.AddPolicy(RoleNames.AdminPolicy, p => p.RequireRole(RoleNames.Admin)));
                    services.AddFilmManagementAuthorization();
                    services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                        .AddScheme<TestAuthOptions, TestAuthHandler>(JwtBearerDefaults.AuthenticationScheme, o => o.Identity = identity);
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(e => e.MapControllers());
                });
            h.Server = new TestServer(builder);
            h.Client = h.Server.CreateSpaClient();
            return h;
        }

        private static StringContent Json(object body) =>
            new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        private static Task<HttpResponseMessage> Edit(HttpClient c, Guid id) =>
            // The full DTO, as FilmEditor sends it ({...metadata, name, description}); the endpoint binds every field.
            c.PatchAsync("/Blobs/editMetadata", Json(new
            {
                id, name = "New name", description = "New description", length = "00:01:00", thumbnailName = "t.jpg",
                blobUrl = $"videos/{id}/master.m3u8", createdOn = DateTimeOffset.UtcNow,
            }));

        private static Task<HttpResponseMessage> Delete(HttpClient c, Guid id) =>
            c.DeleteAsync($"/Blobs/deleteVideo?Id={id}");

        private static Task<HttpResponseMessage> SetAccess(HttpClient c, Guid id, string state, object? price = null) =>
            c.PutAsync($"/Films/{id}/access", Json(new { state, oneTimePrice = price }));

        private static async Task<string?> Code(HttpResponseMessage res)
        {
            var body = await res.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith("{")) return null;
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
        }

        // ── Creator on own films: full CRUD ─────────────────────────────────────────────────────────

        [Theory]
        [InlineData(As.CreatorA)]
        [InlineData(As.CreatorAWithSubscription)]
        public async Task Creator_edits_sets_access_on_and_deletes_their_own_film(As identity)
        {
            using var h = Host(identity);

            Assert.Equal(HttpStatusCode.OK, (await Edit(h.Client, FilmOfA)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SetAccess(h.Client, FilmOfA, "Free")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SetAccess(h.Client, FilmOfA, "Subscribe")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Delete(h.Client, FilmOfA)).StatusCode);

            Assert.Equal(new[] { FilmOfA }, h.Films.Edited);
            Assert.Equal(new[] { FilmOfA }, h.Films.Deleted);
            Assert.Equal(new[] { AccessState.Free, AccessState.Subscribe }, h.Access.States);
        }

        // ── Creator on someone else's film / an admin-managed film: 403, nothing written ────────────

        public static IEnumerable<object[]> ForeignFilms() => new[]
        {
            new object[] { FilmOfB },      // another creator's film
            new object[] { UnownedFilm },  // legacy / admin upload: admin-managed
        };

        [Theory]
        [MemberData(nameof(ForeignFilms))]
        public async Task Creator_is_403_not_owner_on_a_film_they_do_not_own_and_nothing_is_written(Guid film)
        {
            using var h = Host(As.CreatorA);

            foreach (var res in new[]
                     {
                         await Edit(h.Client, film),
                         await Delete(h.Client, film),
                         await SetAccess(h.Client, film, "Free"),
                     })
            {
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                Assert.Equal(FilmManagementGuard.NotOwnerCode, await Code(res));
            }

            Assert.Empty(h.Films.Edited);
            Assert.Empty(h.Films.Deleted);
            Assert.Empty(h.Access.States);
        }

        [Fact]
        public async Task An_unknown_film_is_404_for_a_creator_not_403()
        {
            using var h = Host(As.CreatorA);
            var unknown = Guid.NewGuid();

            Assert.Equal(HttpStatusCode.NotFound, (await Edit(h.Client, unknown)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Delete(h.Client, unknown)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SetAccess(h.Client, unknown, "Free")).StatusCode);
        }

        [Fact]
        public async Task A_revoked_creator_whose_token_still_says_creator_is_refused_immediately()
        {
            using var h = Host(As.CreatorA);
            h.Creators.Creators.Remove(CreatorA); // revoked in the store; the stac still carries the claim

            var res = await Edit(h.Client, FilmOfA);

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Empty(h.Films.Edited);
        }

        // ── Creator never touches payments ──────────────────────────────────────────────────────────

        [Theory]
        [InlineData("Vod")]
        [InlineData("SubscribeOrVod")]
        public async Task Creator_cannot_put_their_own_film_into_a_priced_state(string state)
        {
            using var h = Host(As.CreatorA);

            var res = await SetAccess(h.Client, FilmOfA, state, new { amount = 1500, currency = "pln" });

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(FilmsAccessController.CreatorPriceForbiddenCode, await Code(res));
            Assert.Empty(h.Access.States);
        }

        [Fact]
        public async Task Creator_cannot_change_access_on_their_own_film_once_an_admin_priced_it()
        {
            // Leaving a priced state deactivates the Stripe price — a payments write.
            using var h = Host(As.CreatorA);

            var res = await SetAccess(h.Client, PricedFilmOfA, "Subscribe");

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(FilmsAccessController.CreatorPriceForbiddenCode, await Code(res));
            Assert.Empty(h.Access.States);
        }

        // ── Admin: unchanged ────────────────────────────────────────────────────────────────────────

        [Theory]
        [MemberData(nameof(ForeignFilms))]
        public async Task Admin_manages_any_film_including_creators_and_unowned(Guid film)
        {
            using var h = Host(As.Admin);

            Assert.Equal(HttpStatusCode.OK, (await Edit(h.Client, film)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await SetAccess(h.Client, film, "Vod", new { amount = 1500, currency = "pln" })).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await Delete(h.Client, film)).StatusCode);
        }

        // ── Non-creators: unchanged ─────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(As.Anonymous, HttpStatusCode.Unauthorized)]
        [InlineData(As.NonSubscriber, HttpStatusCode.Forbidden)]
        [InlineData(As.Subscriber, HttpStatusCode.Forbidden)]
        public async Task Non_creators_cannot_manage_films_or_list_mine(As identity, HttpStatusCode expected)
        {
            using var h = Host(identity);

            Assert.Equal(expected, (await Edit(h.Client, FilmOfA)).StatusCode);
            Assert.Equal(expected, (await Delete(h.Client, FilmOfA)).StatusCode);
            Assert.Equal(expected, (await SetAccess(h.Client, FilmOfA, "Free")).StatusCode);
            Assert.Equal(expected, (await h.Client.GetAsync("/Films/mine")).StatusCode);
            Assert.Empty(h.Films.Edited);
            Assert.Empty(h.Films.Deleted);
        }

        // ── Creator on admin areas: 403 everywhere ──────────────────────────────────────────────────

        public static IEnumerable<object[]> AdminAreas() => new[]
        {
            new object[] { "GET", "/Users" },
            new object[] { "GET", "/Users/GetAllUsersJson" },
            new object[] { "POST", $"/Users/{CreatorB}/roles/creator" },
            new object[] { "DELETE", $"/Users/{CreatorB}/roles/creator" },
            new object[] { "GET", "/Blobs/marketingFilms" },
            new object[] { "POST", "/Blobs" },
            new object[] { "PUT", $"/Films/{FilmOfA}/promo" },
            new object[] { "POST", "/Films/featured" },
            new object[] { "POST", "/Collections" },
            new object[] { "POST", "/Processing/duration-backfill" },
            new object[] { "POST", "/StripeProducts/UpsertSubscriptionPlan" },
        };

        [Theory]
        [MemberData(nameof(AdminAreas))]
        public async Task Creator_is_403_on_admin_areas(string method, string path)
        {
            using var h = Host(As.CreatorA);

            var res = await h.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = Json(new { }) });

            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // ── GET /Films/mine ─────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Films_mine_lists_only_the_callers_own_films()
        {
            using var h = Host(As.CreatorA);

            var res = await h.Client.GetAsync("/Films/mine");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("films").EnumerateArray()
                .Select(f => Guid.Parse(f.GetProperty("id").GetString()!)).ToHashSet();
            Assert.Equal(new HashSet<Guid> { FilmOfA, PricedFilmOfA }, ids);
        }

        // ── Fakes ───────────────────────────────────────────────────────────────────────────────────

        public sealed class TestAuthOptions : AuthenticationSchemeOptions { public As Identity { get; set; } }

        private sealed class TestAuthHandler : AuthenticationHandler<TestAuthOptions>
        {
            public TestAuthHandler(IOptionsMonitor<TestAuthOptions> o, ILoggerFactory l, UrlEncoder e) : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                // Shaped like a production stac: UPPER-cased NameIdentifier, one role claim per role.
                (string id, string[] roles) = Options.Identity switch
                {
                    As.Anonymous => (string.Empty, Array.Empty<string>()),
                    As.NonSubscriber => (Guid.NewGuid().ToString(), new[] { RoleNames.NonSubscriber }),
                    As.Subscriber => (Guid.NewGuid().ToString(), new[] { RoleNames.Subscriber }),
                    As.CreatorA => (CreatorA, new[] { RoleNames.NonSubscriber, RoleNames.Creator }),
                    As.CreatorAWithSubscription => (CreatorA, new[] { RoleNames.Subscriber, RoleNames.Creator }),
                    As.CreatorB => (CreatorB, new[] { RoleNames.NonSubscriber, RoleNames.Creator }),
                    As.Admin => (AdminId, new[] { RoleNames.Admin }),
                    _ => throw new ArgumentOutOfRangeException(),
                };
                if (Options.Identity == As.Anonymous) return Task.FromResult(AuthenticateResult.NoResult());

                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToUpperInvariant()) };
                claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }

        internal sealed class RecordingFilmService : IFilmService
        {
            public readonly List<Guid> Edited = new();
            public readonly List<Guid> Deleted = new();

            public Task<VideoMetadataDto> EditVideoMetadata(VideoMetadataDto metadata)
            {
                Edited.Add(metadata.Id);
                return Task.FromResult(metadata);
            }

            public Task DeleteVideoBlobWithMetadata(Guid Id)
            {
                Deleted.Add(Id);
                return Task.CompletedTask;
            }

            public Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string search, int pageNumber, int pageSize, bool marketingOnly = false,
                string? viewerUserId = null, CatalogSort sort = CatalogSort.Newest) => throw new NotSupportedException();
            public Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null) => throw new NotSupportedException();
            public Task<VideoMetadataDto> GetVideoMetadata(Guid Id) => throw new NotSupportedException();
            public Task<VideoMetadataDto> GetVideoMetadata(Guid Id, string? viewerUserId) => throw new NotSupportedException();
            public Task<VideoMetadataDto> SaveVideoMetadata(VideoMetadataDto metadata) => throw new NotSupportedException();
        }

        internal sealed class RecordingAccessService : IAccessService
        {
            public readonly List<AccessState> States = new();

            public Task<AccessSetOutcome> SetAccessAsync(Guid videoId, AccessState state, OneTimePriceInfo oneTimePrice, bool? freeForRegistered = null)
            {
                States.Add(state);
                return Task.FromResult(AccessSetOutcome.Ok);
            }
        }

        /// <summary>Only GetVideoMetadata is consulted (for HasOneTimePrice) on the creator access path.</summary>
        private sealed class PricedFilmsRepository : IFilmsRepository
        {
            private readonly Guid _priced;
            public PricedFilmsRepository(Guid priced) => _priced = priced;

            public Task<VideoMetadataDto> GetVideoMetadata(Guid videoId)
            {
                var m = new VideoMetadataDto(videoId, "n", "d", "00:10:00", "", "", DateTime.UtcNow) { HasOneTimePrice = videoId == _priced };
                return Task.FromResult(m);
            }

            public Task<VideoMetadataDto> GetVideoMetadata(Guid videoId, string? viewerUserId) => GetVideoMetadata(videoId);
            public Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string search, int pageNumber, int pageSize, bool marketingOnly = false,
                CatalogSort sort = CatalogSort.Newest, string? viewerUserId = null) => throw new NotSupportedException();
            public Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null) => throw new NotSupportedException();
            public Task<VideoMetadataDto> SaveVideoMetadata(VideoMetadataDto metadata) => throw new NotSupportedException();
            public Task<VideoMetadataDto> EditVideoMetadata(VideoMetadataDto metadata) => throw new NotSupportedException();
            public Task<bool> SetAccessFlags(Guid videoId, bool isPublic, bool includedInSubscription, bool? freeForRegistered = null) => throw new NotSupportedException();
            public Task<bool> SetCommentsEnabled(Guid videoId, bool enabled) => throw new NotSupportedException();
            public Task DeleteVideoMetadata(Guid id) => throw new NotSupportedException();
        }
    }
}
