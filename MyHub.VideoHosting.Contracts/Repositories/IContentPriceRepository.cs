using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>Persists the Stripe-price -> content mapping used by the one-time purchase flow.</summary>
    public interface IContentPriceRepository
    {
        /// <summary>Records that a Stripe price unlocks the given video/collection (Active=true), storing the
        /// immutable amount+currency for display. Returns the new row id.</summary>
        Task<Guid> AddContentPrice(string stripePriceId, ContentTargetType targetType, Guid targetId, long? unitAmount, string currency);

        /// <summary>Deactivate any active ContentPrice(s) for a target (local Active=false). Used by the
        /// access service when a video leaves the buy-outright path. Returns the affected StripePriceIds so
        /// the caller can also deactivate them in Stripe. (Stripe-side is the caller's concern.)</summary>
        Task<List<string>> DeactivateForTarget(ContentTargetType targetType, Guid targetId);

        /// <summary>Reprice in ONE local transaction: deactivate the target's active ContentPrice(s) and record
        /// <paramref name="stripePriceId"/> as its new active price. Either both happen or neither does, so a
        /// failure leaves the old price active. Returns the replaced StripePriceIds so the caller can archive
        /// them in Stripe after the commit. (Stripe-side is the caller's concern.)</summary>
        Task<List<string>> ReplaceActiveForTarget(ContentTargetType targetType, Guid targetId, string stripePriceId, long? unitAmount, string currency);

        /// <summary>The active content mapping for a Stripe price, or null if the price is not a one-time content price.</summary>
        Task<ContentPriceInfo?> GetActiveByStripePriceId(string stripePriceId);

        /// <summary>Reconciliation: flip local Active=false for a Stripe price that is no longer active
        /// (deactivated in the Stripe panel or via webhook). Returns true if a row was flipped.</summary>
        Task<bool> DeactivateByStripePriceId(string stripePriceId);

        /// <summary>The active price that unlocks a given video/collection (so the buy-button knows what to purchase), or null.</summary>
        Task<ContentPriceInfo?> GetActiveForTarget(ContentTargetType targetType, Guid targetId);
    }
}
