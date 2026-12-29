using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    // A price deactivated in the Stripe panel leaves the local ContentPrice Active=true — a dead buy button
    // (click, no charge). The buy-time guard reconciles: verify with Stripe before checkout, and if it's
    // inactive, flip the local flag and refuse. Driven through the real checkout endpoint with the fake
    // provider reporting the price inactive.
    [Collection("app")]
    public class PriceReconciliationTests
    {
        private readonly AppFixture _app;
        public PriceReconciliationTests(AppFixture app) => _app = app;

        [Fact]
        public async Task Buying_a_Stripe_deactivated_price_is_refused_and_flips_local_active_off()
        {
            const string stripePriceId = "price_dead";
            var email = $"buyer-{Guid.NewGuid():N}@test.local";
            var videoId = Guid.NewGuid();

            using (var scope = _app.NewScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
                var u = new MyHubUser { UserName = email, Email = email };
                Assert.True((await users.CreateAsync(u, "Buyer!2026")).Succeeded);
                u.StripeCustomerId = "cus_test";
                await users.UpdateAsync(u);

                db.VideosMetadata.Add(new VideoMetadata
                {
                    Id = videoId, Name = "vod", Description = "", Length = "", ThumbnailName = "",
                    BlobUrl = "", CreatedOn = DateTimeOffset.UtcNow, IsPublic = false, IncludedInSubscription = false,
                });
                db.ContentPrices.Add(new ContentPrice
                {
                    Id = Guid.NewGuid(), StripePriceId = stripePriceId, TargetType = ContentTargetType.Video,
                    TargetId = videoId, Active = true, UnitAmount = 1500, Currency = "pln",
                });
                await db.SaveChangesAsync();
            }

            _app.Stripe.PriceIsActive = false; // Stripe now reports this price inactive
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "/StripeCheckout/CreateContentSession")
                {
                    Content = new StringContent($"{{\"priceId\":\"{stripePriceId}\"}}", Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _app.MintAdminToken(email: email));

                var res = await _app.Client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Conflict, res.StatusCode); // buy path refused, no checkout opened

                using var scope = _app.NewScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var stillActive = await db.ContentPrices.AnyAsync(p => p.StripePriceId == stripePriceId && p.Active);
                Assert.False(stillActive); // local row reconciled to Active=false
            }
            finally
            {
                _app.Stripe.PriceIsActive = true; // restore for other tests in the collection
            }
        }
    }
}
