using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // The regression that shipped: SetAccessRequest.OneTimePrice was implicitly [Required] (non-nullable
    // reference under NRT), so only 2 of the 4 states (Vod/SubscribeOrVod, which carry a price) could save
    // while Free/Subscribe 400'd — and every unit test passed because none crossed the HTTP boundary. This
    // drives all four states through the real endpoint + real model binding.
    [Collection("app")]
    public class AccessStateMatrixTests
    {
        private readonly AppFixture _app;
        public AccessStateMatrixTests(AppFixture app) => _app = app;

        [Theory]
        [InlineData("Free", false, true, false)]            // state, seedActivePrice, expectPublic, expectInSub
        [InlineData("Subscribe", false, false, true)]
        [InlineData("Vod", true, false, false)]
        [InlineData("SubscribeOrVod", true, false, true)]
        public async Task Each_access_state_round_trips(string state, bool seedActivePrice, bool expectPublic, bool expectInSub)
        {
            var id = await SeedVideoAsync(seedActivePrice);

            var req = new HttpRequestMessage(HttpMethod.Put, $"/Films/{id}/access")
            {
                Content = new StringContent($"{{\"state\":\"{state}\"}}", Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken());

            var res = await _app.Client.SendAsync(req);
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);

            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var v = await db.VideosMetadata.AsNoTracking().FirstAsync(x => x.Id == id);
            Assert.Equal(expectPublic, v.IsPublic);
            Assert.Equal(expectInSub, v.IncludedInSubscription);
            // Vod/SubscribeOrVod keep an active price; Free/Subscribe carry none.
            var hasActivePrice = await db.ContentPrices.AnyAsync(p => p.TargetId == id && p.Active);
            Assert.Equal(seedActivePrice, hasActivePrice);
        }

        // A priced seed keeps AccessService off the Stripe-create path (it only creates when moving into a
        // Vod state with NO existing price), so the whole matrix runs with zero Stripe calls.
        private async Task<Guid> SeedVideoAsync(bool withActivePrice)
        {
            var id = Guid.NewGuid();
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.VideosMetadata.Add(new VideoMetadata
            {
                Id = id, Name = "matrix", Description = "", Length = "", ThumbnailName = "",
                BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow,
                IsPublic = false, IncludedInSubscription = true, VideoFormat = VideoFormat.TwoD,
            });
            if (withActivePrice)
            {
                db.ContentPrices.Add(new ContentPrice
                {
                    Id = Guid.NewGuid(), StripePriceId = "price_seed", TargetType = ContentTargetType.Video,
                    TargetId = id, Active = true, UnitAmount = 1500, Currency = "pln",
                });
            }
            await db.SaveChangesAsync();
            return id;
        }
    }
}
