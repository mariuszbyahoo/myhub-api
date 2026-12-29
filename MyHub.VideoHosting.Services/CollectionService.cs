using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Collections;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>The one place that manages collections (courses) and their one-time price. See
    /// <see cref="ICollectionService"/>. Pricing mirrors AccessService: create the Stripe one-time price +
    /// ContentPrice mapping (targeting the collection) when a price is set, deactivate it (local +
    /// best-effort Stripe) when removed — so the webhook/resolver/checkout paths, which key off the
    /// ContentPrice mapping, treat a collection exactly like a video with zero collection-specific code.</summary>
    public class CollectionService : ICollectionService
    {
        private readonly ICollectionRepository _collections;
        private readonly IContentPriceRepository _prices;
        private readonly IStripeProductsService _stripe;
        private readonly ISubscriptionPlanService _plans;
        private readonly ILogger<CollectionService> _logger;

        public CollectionService(ICollectionRepository collections, IContentPriceRepository prices,
            IStripeProductsService stripe, ISubscriptionPlanService plans, ILogger<CollectionService> logger)
        {
            _collections = collections;
            _prices = prices;
            _stripe = stripe;
            _plans = plans;
            _logger = logger;
        }

        public Task<CollectionDto> CreateAsync(string name, string description) =>
            _collections.Create(name, description);

        public Task<IReadOnlyList<CollectionDto>> GetAllAsync() =>
            _collections.GetAll();

        public Task<CollectionDetailsDto?> GetByIdAsync(Guid id) =>
            _collections.GetById(id);

        public Task<bool> RenameAsync(Guid id, string name, string description) =>
            _collections.Rename(id, name, description);

        public async Task<bool> DeleteAsync(Guid id)
        {
            if (!await _collections.Exists(id)) return false;
            // Deactivate the price BEFORE removing the collection, so no active ContentPrice keeps
            // advertising a buy button for a collection that no longer exists.
            await DeactivatePriceAsync(id);
            return await _collections.Delete(id);
        }

        public async Task<CollectionAssignOutcome> AssignVideoAsync(Guid collectionId, Guid videoId)
        {
            if (!await _collections.Exists(collectionId)) return CollectionAssignOutcome.CollectionNotFound;
            var ok = await _collections.AssignVideo(collectionId, videoId);
            return ok ? CollectionAssignOutcome.Ok : CollectionAssignOutcome.VideoNotFound;
        }

        public async Task<CollectionAssignOutcome> UnassignVideoAsync(Guid collectionId, Guid videoId)
        {
            if (!await _collections.Exists(collectionId)) return CollectionAssignOutcome.CollectionNotFound;
            var ok = await _collections.UnassignVideo(videoId);
            return ok ? CollectionAssignOutcome.Ok : CollectionAssignOutcome.VideoNotFound;
        }

        public async Task<CollectionSetPriceOutcome> SetPriceAsync(Guid collectionId, OneTimePriceInfo price)
        {
            if (!await _collections.Exists(collectionId)) return CollectionSetPriceOutcome.NotFound;
            if (price == null || price.Amount <= 0 || string.IsNullOrWhiteSpace(price.Currency))
                return CollectionSetPriceOutcome.PriceRequired;
            // The exact case KAN-69 was reported as: a collection priced below Stripe's per-currency floor
            // saved cleanly and only blew up for the buyer at checkout. Refuse it before the reprice, so a
            // rejected save also leaves the CURRENT price untouched rather than deactivating it for nothing.
            if (StripeMinimumChargePolicy.IsBelowMinimum(price.Amount, price.Currency))
                return CollectionSetPriceOutcome.PriceBelowStripeMinimum;

            var plan = await _plans.FetchSubscriptionPlan();
            var productId = plan?.Id;
            if (string.IsNullOrWhiteSpace(productId)) return CollectionSetPriceOutcome.PaymentsNotConfigured;

            // KAN-187: create first, retire the old price last. Deactivating first left the collection with no
            // price at all whenever the create failed. Order: (1) new Stripe price, (2) one local transaction
            // swapping the active ContentPrice row, (3) best-effort archive of the old Stripe price(s).
            var created = await _stripe.CreateOneTimeStripePrice(productId, price.Currency, (int)price.Amount,
                ContentTargetType.Collection, collectionId);

            List<string> replaced;
            try
            {
                replaced = await _prices.ReplaceActiveForTarget(ContentTargetType.Collection, collectionId,
                    created.Id, created.UnitAmount, created.Currency);
            }
            catch (Exception ex)
            {
                // The local swap rolled back, so the old price is still the active one. Compensate by archiving
                // the new Stripe price, which nothing points at, then surface the failure.
                _logger.LogError(ex, "Reprice of collection {CollectionId} failed after Stripe price {PriceId} was created; archiving it, the previous price stays active.",
                    collectionId, created.Id);
                await ArchiveStripePricesAsync(collectionId, new[] { created.Id });
                throw;
            }

            await ArchiveStripePricesAsync(collectionId, replaced);
            return CollectionSetPriceOutcome.Ok;
        }

        public async Task<bool> RemovePriceAsync(Guid collectionId)
        {
            if (!await _collections.Exists(collectionId)) return false;
            await DeactivatePriceAsync(collectionId);
            return true;
        }

        // Deactivate the local ContentPrice mapping (authoritative — makes the collection unbuyable at once)
        // and best-effort the Stripe price. A Stripe hiccup can't strand money because the local flag already
        // gates the buy button. Mirrors AccessService's leaving-Vod path.
        private async Task DeactivatePriceAsync(Guid collectionId)
        {
            var stripePriceIds = await _prices.DeactivateForTarget(ContentTargetType.Collection, collectionId);
            await ArchiveStripePricesAsync(collectionId, stripePriceIds);
        }

        // Best-effort: the local Active flag is what gates the buy button, so a Stripe failure here is logged,
        // not thrown — the price is unreachable from MyHub either way.
        private async Task ArchiveStripePricesAsync(Guid collectionId, IEnumerable<string> stripePriceIds)
        {
            foreach (var pid in stripePriceIds)
            {
                try { await _stripe.TogglePriceState(pid); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not archive Stripe price {PriceId} of collection {CollectionId}; it is inactive locally.",
                        pid, collectionId);
                }
            }
        }
    }
}
