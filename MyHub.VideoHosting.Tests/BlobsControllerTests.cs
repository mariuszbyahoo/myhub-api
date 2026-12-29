using MyHub.VideoHosting.Tests.Creator;
using MyHub.VideoHosting.API.Auth;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Infrastructure.Storage;
using MyHub.VideoHosting.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MyHub.VideoHosting.Tests
{
    // KAN-205: BlobsController had no tests. Pins the catalog + getMetadata access rules at the REAL HTTP
    // boundary, with the REAL FilmService (ownership stamping) over a fake films repository + fake
    // entitlement store:
    //   * the catalog (/Blobs/films) is anonymous-reachable and returns the SAME films for every viewer —
    //     public, premium (subscription), free-for-registered and one-time-priced alike; the viewer only
    //     changes the per-tile `owned` flag, which is true exactly for the films the viewer holds an
    //     entitlement for;
    //   * getMetadata is anonymous-reachable for every access state (it is the film page's descriptor;
    //     playback is gated separately by PlaybackController + the media Worker's signed token, and the
    //     BlobUrl it carries is a storage key, not a credential);
    //   * marketingFilms and every write route are admin-only (401 anonymous / 403 subscriber).
    public class BlobsControllerTests
    {
        public enum As { Anonymous, Subscriber, EntitledBuyer, Admin }

        private const string MediaBase = "https://media.test.local";
        private static readonly Guid PublicFilm = Guid.NewGuid();
        private static readonly Guid PremiumFilm = Guid.NewGuid();
        private static readonly Guid RegisteredFilm = Guid.NewGuid();
        private static readonly Guid OneTimeFilm = Guid.NewGuid();
        private static readonly Guid[] CatalogOrder = { PublicFilm, PremiumFilm, RegisteredFilm, OneTimeFilm };

        private sealed class Hosted : IDisposable
        {
            public TestServer Server = null!;
            public HttpClient Client = null!;
            public FakeFilmsRepository Films = null!;
            public FakeEntitlements Entitlements = null!;
            public void Dispose() { Client.Dispose(); Server.Dispose(); }
        }

        private static Hosted Host(As identity)
        {
            var h = new Hosted { Films = new FakeFilmsRepository(), Entitlements = new FakeEntitlements() };
            // The buyer owns exactly the one-time film.
            h.Entitlements.Owned["buyer-id"] = new HashSet<Guid> { OneTimeFilm };
            var builder = new WebHostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSpaOrigin();
                    services.AddControllers().AddApplicationPart(typeof(BlobsController).Assembly);
                    services.AddSingleton<IFilmsRepository>(h.Films);
                    services.AddSingleton<IEntitlementRepository>(h.Entitlements);
                    services.AddSingleton<IVideoStorageProviderResolver>(new UnusedStorage());
                    services.AddScoped<IFilmService, FilmService>();
                    services.AddSingleton<ICreatorRepository>(new FakeCreatorRepository { AnyFilmExists = true });
                    services.AddFilmManagementAuthorization();
                    services.AddSingleton(new R2Options { PublicBaseUrl = MediaBase + "/" });
                    services.AddLogging();
                    services.AddRouting();
                    services.AddAuthorization(o => o.AddPolicy(RoleNames.AdminPolicy, p => p.RequireRole(RoleNames.Admin)));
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

        private static async Task<JsonElement> Body(HttpResponseMessage res) =>
            JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

        // ── Catalog ──────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(As.Anonymous)]
        [InlineData(As.Subscriber)]
        [InlineData(As.EntitledBuyer)]
        [InlineData(As.Admin)]
        public async Task Catalog_returns_every_film_in_the_same_order_for_every_viewer(As identity)
        {
            using var h = Host(identity);

            var res = await h.Client.GetAsync("/Blobs/films");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var ids = (await Body(res)).GetProperty("films").EnumerateArray()
                .Select(f => f.GetProperty("id").GetGuid()).ToArray();
            Assert.Equal(CatalogOrder, ids);
            Assert.False(h.Films.LastMarketingOnly);
        }

        [Fact]
        public async Task Anonymous_catalog_marks_nothing_owned_and_never_queries_entitlements()
        {
            using var h = Host(As.Anonymous);

            var films = (await Body(await h.Client.GetAsync("/Blobs/films"))).GetProperty("films").EnumerateArray().ToList();

            Assert.All(films, f => Assert.False(f.GetProperty("owned").GetBoolean()));
            Assert.Equal(0, h.Entitlements.Calls);
        }

        [Fact]
        public async Task A_subscriber_without_entitlements_owns_nothing_even_on_subscription_films()
        {
            // `owned` means a lifetime entitlement, not "can watch": a subscription never flips it.
            using var h = Host(As.Subscriber);

            var films = (await Body(await h.Client.GetAsync("/Blobs/films"))).GetProperty("films").EnumerateArray().ToList();

            Assert.All(films, f => Assert.False(f.GetProperty("owned").GetBoolean()));
            Assert.Equal(1, h.Entitlements.Calls);   // one batched lookup for the whole page
        }

        [Fact]
        public async Task An_entitled_buyer_owns_exactly_the_purchased_film()
        {
            using var h = Host(As.EntitledBuyer);

            var films = (await Body(await h.Client.GetAsync("/Blobs/films"))).GetProperty("films").EnumerateArray()
                .ToDictionary(f => f.GetProperty("id").GetGuid(), f => f.GetProperty("owned").GetBoolean());

            Assert.True(films[OneTimeFilm]);
            Assert.False(films[PublicFilm]);
            Assert.False(films[PremiumFilm]);
            Assert.False(films[RegisteredFilm]);
            Assert.Equal(1, h.Entitlements.Calls);
            Assert.Equal("buyer-id", h.Entitlements.LastUserId);
        }

        [Fact]
        public async Task Catalog_tiles_carry_the_access_flags_and_the_public_poster_url()
        {
            using var h = Host(As.Anonymous);

            var films = (await Body(await h.Client.GetAsync("/Blobs/films"))).GetProperty("films").EnumerateArray()
                .ToDictionary(f => f.GetProperty("id").GetGuid());

            Assert.True(films[PublicFilm].GetProperty("isPublic").GetBoolean());
            Assert.False(films[PremiumFilm].GetProperty("isPublic").GetBoolean());
            Assert.True(films[PremiumFilm].GetProperty("includedInSubscription").GetBoolean());
            Assert.True(films[RegisteredFilm].GetProperty("freeForRegistered").GetBoolean());
            Assert.True(films[OneTimeFilm].GetProperty("hasOneTimePrice").GetBoolean());
            Assert.False(films[OneTimeFilm].GetProperty("includedInSubscription").GetBoolean());
            // Trailing slash on the configured base is normalized; no thumbnail -> null (gradient poster).
            Assert.Equal($"{MediaBase}/thumbnails/{PublicFilm}.jpg", films[PublicFilm].GetProperty("thumbnailUrl").GetString());
            Assert.Equal(JsonValueKind.Null, films[PremiumFilm].GetProperty("thumbnailUrl").ValueKind);
        }

        // ── Marketing row: admin only ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(As.Anonymous, HttpStatusCode.Unauthorized)]
        [InlineData(As.Subscriber, HttpStatusCode.Forbidden)]
        [InlineData(As.EntitledBuyer, HttpStatusCode.Forbidden)]
        [InlineData(As.Admin, HttpStatusCode.OK)]
        public async Task Marketing_films_are_admin_only(As identity, HttpStatusCode expected)
        {
            using var h = Host(identity);

            var res = await h.Client.GetAsync("/Blobs/marketingFilms");

            Assert.Equal(expected, res.StatusCode);
            Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, h.Films.ListCalls);
            if (expected == HttpStatusCode.OK) Assert.True(h.Films.LastMarketingOnly);
        }

        // ── getMetadata ──────────────────────────────────────────────────────────────────────────

        public static IEnumerable<object[]> EveryFilmForEveryViewer() =>
            from film in CatalogOrder
            from who in new[] { As.Anonymous, As.Subscriber, As.EntitledBuyer }
            select new object[] { film, who };

        [Theory]
        [MemberData(nameof(EveryFilmForEveryViewer))]
        public async Task GetMetadata_is_reachable_for_every_access_state_and_viewer(Guid film, As identity)
        {
            using var h = Host(identity);

            var res = await h.Client.GetAsync($"/Blobs/getMetadata?Id={film}");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await Body(res);
            Assert.Equal(film, body.GetProperty("id").GetGuid());
            // The access flags the client derives hasAccess from are mirrored verbatim.
            var expected = h.Films.Meta(film);
            Assert.Equal(expected.IsPublic, body.GetProperty("isPublic").GetBoolean());
            Assert.Equal(expected.IncludedInSubscription, body.GetProperty("includedInSubscription").GetBoolean());
            Assert.Equal(expected.FreeForRegistered, body.GetProperty("freeForRegistered").GetBoolean());
            Assert.Equal(expected.HasOneTimePrice, body.GetProperty("hasOneTimePrice").GetBoolean());
        }

        [Fact]
        public async Task GetMetadata_enriches_the_poster_url()
        {
            using var h = Host(As.Anonymous);

            var body = await Body(await h.Client.GetAsync($"/Blobs/getMetadata?Id={PublicFilm}"));

            Assert.Equal($"{MediaBase}/thumbnails/{PublicFilm}.jpg", body.GetProperty("thumbnailUrl").GetString());
        }

        [Fact]
        public async Task GetMetadata_for_an_unknown_film_is_404()
        {
            using var h = Host(As.Anonymous);

            var res = await h.Client.GetAsync($"/Blobs/getMetadata?Id={Guid.NewGuid()}");

            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        [Theory]
        [InlineData("not-a-guid")]
        [InlineData("")]
        public async Task GetMetadata_with_an_invalid_id_is_400(string id)
        {
            using var h = Host(As.Anonymous);

            var res = await h.Client.GetAsync($"/Blobs/getMetadata?Id={id}");

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(0, h.Films.MetaCalls);
        }

        // ── Writes: admin only ───────────────────────────────────────────────────────────────────

        private static StringContent MetadataJson(Guid id) => new(JsonSerializer.Serialize(new
        {
            id, name = "N", description = "D", length = "00:01:00", thumbnailName = "t.jpg", blobUrl = $"videos/{id}/master.m3u8",
            createdOn = DateTimeOffset.UtcNow,
        }), Encoding.UTF8, "application/json");

        public static IEnumerable<object[]> WriteMatrix()
        {
            foreach (var route in new[] { "edit", "save", "delete" })
            {
                yield return new object[] { route, As.Anonymous, HttpStatusCode.Unauthorized };
                yield return new object[] { route, As.Subscriber, HttpStatusCode.Forbidden };
                yield return new object[] { route, As.EntitledBuyer, HttpStatusCode.Forbidden };
            }
        }

        private static Task<HttpResponseMessage> Write(HttpClient client, string route, Guid id) => route switch
        {
            "edit" => client.PatchAsync("/Blobs/editMetadata", MetadataJson(id)),
            "save" => client.PostAsync("/Blobs", MetadataJson(id)),
            "delete" => client.DeleteAsync($"/Blobs/deleteVideo?Id={id}"),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };

        [Theory]
        [MemberData(nameof(WriteMatrix))]
        public async Task Metadata_writes_are_refused_to_non_admins_and_touch_nothing(string route, As identity, HttpStatusCode expected)
        {
            using var h = Host(identity);

            var res = await Write(h.Client, route, PremiumFilm);

            Assert.Equal(expected, res.StatusCode);
            Assert.Equal(0, h.Films.Writes);
        }

        [Theory]
        [InlineData("edit", HttpStatusCode.OK)]
        [InlineData("save", HttpStatusCode.Created)]
        [InlineData("delete", HttpStatusCode.NoContent)]
        public async Task Admin_metadata_writes_reach_the_service(string route, HttpStatusCode expected)
        {
            using var h = Host(As.Admin);

            var res = await Write(h.Client, route, PremiumFilm);

            Assert.Equal(expected, res.StatusCode);
            Assert.Equal(1, h.Films.Writes);
        }

        // ── fakes ────────────────────────────────────────────────────────────────────────────────

        public sealed class TestAuthOptions : AuthenticationSchemeOptions { public As Identity { get; set; } }

        private sealed class TestAuthHandler : AuthenticationHandler<TestAuthOptions>
        {
            public TestAuthHandler(IOptionsMonitor<TestAuthOptions> o, ILoggerFactory l, UrlEncoder e) : base(o, l, e) { }

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (Options.Identity == As.Anonymous) return Task.FromResult(AuthenticateResult.NoResult());
                var (id, role) = Options.Identity switch
                {
                    As.Admin => ("admin-id", RoleNames.Admin),
                    As.EntitledBuyer => ("buyer-id", RoleNames.NonSubscriber),
                    _ => ("subscriber-id", RoleNames.Subscriber),
                };
                var claims = new[] { new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Role, role) };
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), Scheme.Name);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
        }

        internal sealed class FakeFilmsRepository : IFilmsRepository
        {
            public int ListCalls, MetaCalls, Writes;
            public bool LastMarketingOnly;

            public VideoMetadataDto Meta(Guid id)
            {
                var m = new VideoMetadataDto(id, $"Film {id}", "desc", "00:10:00",
                    id == PublicFilm ? $"{id}.jpg" : null!, $"videos/{id}/master.m3u8", DateTimeOffset.UtcNow);
                m.IsPublic = id == PublicFilm;
                m.IncludedInSubscription = id != OneTimeFilm;
                m.FreeForRegistered = id == RegisteredFilm;
                m.HasOneTimePrice = id == OneTimeFilm;
                return m;
            }

            private static FilmTileDto Tile(VideoMetadataDto m) => new(m.Id, m.Name, m.Description, m.ThumbnailName, m.Length,
                m.CreatedOn.ToString("o"), m.BlobUrl)
            {
                IsPublic = m.IsPublic,
                IncludedInSubscription = m.IncludedInSubscription,
                FreeForRegistered = m.FreeForRegistered,
                HasOneTimePrice = m.HasOneTimePrice,
            };

            public Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null) => throw new NotImplementedException();
            public Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string search, int pageNumber, int pageSize, bool marketingOnly = false,
                MyHub.VideoHosting.Contracts.Enums.CatalogSort sort = default, string? viewerUserId = null)
            {
                ListCalls++;
                LastMarketingOnly = marketingOnly;
                return Task.FromResult(new FilmsPaginatedResultDto
                {
                    Films = CatalogOrder.Select(id => Tile(Meta(id))).ToList(),
                    CurrentPage = pageNumber,
                    TotalPages = 1,
                    HasMore = false,
                });
            }

            public Task<VideoMetadataDto> GetVideoMetadata(Guid videoId, string? viewerUserId) => GetVideoMetadata(videoId);

            public Task<VideoMetadataDto> GetVideoMetadata(Guid videoId)
            {
                MetaCalls++;
                return Task.FromResult(CatalogOrder.Contains(videoId) ? Meta(videoId) : null!);
            }

            public Task<VideoMetadataDto> SaveVideoMetadata(VideoMetadataDto metadata) { Writes++; return Task.FromResult(metadata); }
            public Task<VideoMetadataDto> EditVideoMetadata(VideoMetadataDto metadata) { Writes++; return Task.FromResult(metadata); }
            public Task DeleteVideoMetadata(Guid id) { Writes++; return Task.CompletedTask; }
            public Task<bool> SetAccessFlags(Guid videoId, bool isPublic, bool includedInSubscription, bool? freeForRegistered = null) => throw new NotImplementedException();
            public Task<bool> SetCommentsEnabled(Guid videoId, bool enabled) => throw new NotImplementedException();
        }

        internal sealed class FakeEntitlements : IEntitlementRepository
        {
            public readonly Dictionary<string, HashSet<Guid>> Owned = new();
            public int Calls;
            public string? LastUserId;

            public Task<IReadOnlySet<Guid>> GetOwnedVideoIds(string? userId, IReadOnlyCollection<Guid> videoIds)
            {
                Calls++;
                LastUserId = userId;
                IReadOnlySet<Guid> owned = userId != null && Owned.TryGetValue(userId, out var set)
                    ? set.Where(videoIds.Contains).ToHashSet()
                    : new HashSet<Guid>();
                return Task.FromResult(owned);
            }

            public Task<Guid> AddEntitlement(string userId, Contracts.Enums.ContentTargetType targetType, Guid targetId, string stripePriceId,
                string paymentReference, DateTime accessFromUtc, DateTime? consentRecordedUtc = null, string? waiverVersion = null) => throw new NotImplementedException();
            public Task<bool> HasVideoEntitlement(string userId, Guid videoId) => throw new NotImplementedException();
            public Task<IReadOnlyList<EntitlementInfo>> GetUserEntitlements(string userId) => throw new NotImplementedException();
            public Task<WithdrawableEntitlement?> GetOwnedEntitlement(Guid entitlementId, string userId) => throw new NotImplementedException();
            public Task<bool> MarkWithdrawn(Guid entitlementId, DateTime withdrawnAtUtc) => throw new NotImplementedException();
            public Task<WithdrawableEntitlement?> GetByPaymentReference(string? paymentReference) => throw new NotImplementedException();
        }

        // DeleteVideoBlobWithMetadata resolves the R2 provider; the deletes are no-ops here.
        private sealed class UnusedStorage : IVideoStorageProviderResolver, IVideoStorageProvider
        {
            public IVideoStorageProvider Resolve(VideoFormat format) => this;
            public VideoFormat Format => VideoFormat.TwoD;
            public Task DeleteAsync(string storagePath, CancellationToken ct = default) => Task.CompletedTask;
            public Task DeletePrefixAsync(string prefix, CancellationToken ct = default) => Task.CompletedTask;
            public Task UploadAsync(string storagePath, Stream content, string contentType, CancellationToken ct = default, long? contentLength = null) => throw new NotImplementedException();
            public string CreatePresignedPutUrl(string storagePath, string contentType, TimeSpan expiry) => throw new NotImplementedException();
            public Task<bool> ExistsAsync(string storagePath, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Stream> DownloadAsync(string storagePath, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<string> GetSignedReadUrlAsync(string storagePath, TimeSpan expiry) => throw new NotImplementedException();
        }
    }
}
