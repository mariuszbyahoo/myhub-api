using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// KAN-187 on a REAL PostgreSQL: ReplaceActiveForTarget swaps a target's active ContentPrice inside one
    /// transaction, under the partial unique index (one Active row per target) and the retrying execution
    /// strategy — neither of which the in-memory provider the unit suite uses can model.
    ///
    /// <para>
    /// Not run by the PR gate (that workflow runs the unit suite only — this project needs Docker for
    /// Testcontainers), but it runs on any box with a daemon.
    /// </para>
    /// </summary>
    [Collection("app")]
    public class ContentPriceReplaceTests
    {
        private readonly AppFixture _app;

        public ContentPriceReplaceTests(AppFixture app) => _app = app;

        private async Task<string> SeedActivePrice(Guid targetId)
        {
            var priceId = "price_old_" + Guid.NewGuid().ToString("N");
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ContentPrices.Add(new ContentPrice
            {
                Id = Guid.NewGuid(),
                StripePriceId = priceId,
                TargetType = ContentTargetType.Collection,
                TargetId = targetId,
                Active = true,
                UnitAmount = 4900,
                Currency = "pln"
            });
            await db.SaveChangesAsync();
            return priceId;
        }

        private async Task<ContentPrice[]> ActiveRows(Guid targetId)
        {
            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.ContentPrices.AsNoTracking()
                .Where(c => c.TargetType == ContentTargetType.Collection && c.TargetId == targetId && c.Active)
                .ToArrayAsync();
        }

        [Fact]
        public async Task Replace_leaves_exactly_one_active_row_and_returns_the_replaced_price()
        {
            var targetId = Guid.NewGuid();
            var oldPriceId = await SeedActivePrice(targetId);
            var newPriceId = "price_new_" + Guid.NewGuid().ToString("N");

            using (var scope = _app.NewScope())
            {
                var replaced = await scope.ServiceProvider.GetRequiredService<IContentPriceRepository>()
                    .ReplaceActiveForTarget(ContentTargetType.Collection, targetId, newPriceId, 9900, "pln");
                Assert.Equal(new[] { oldPriceId }, replaced);
            }

            var active = Assert.Single(await ActiveRows(targetId));
            Assert.Equal(newPriceId, active.StripePriceId);
            Assert.Equal(9900, active.UnitAmount);
        }

        [Fact]
        public async Task A_failed_insert_rolls_back_the_deactivation()
        {
            var targetId = Guid.NewGuid();
            var oldPriceId = await SeedActivePrice(targetId);

            using (var scope = _app.NewScope())
            {
                // A NULL StripePriceId violates the column's NOT NULL — the insert fails AFTER the old row's
                // deactivation was already saved inside the transaction.
                await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                    scope.ServiceProvider.GetRequiredService<IContentPriceRepository>()
                        .ReplaceActiveForTarget(ContentTargetType.Collection, targetId, null!, 9900, "pln"));
            }

            Assert.Equal(oldPriceId, Assert.Single(await ActiveRows(targetId)).StripePriceId);
        }
    }
}
