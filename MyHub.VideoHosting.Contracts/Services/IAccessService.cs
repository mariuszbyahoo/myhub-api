using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>PriceBelowStripeMinimum is deliberately distinct from PriceRequired: "you gave me nothing"
    /// and "you gave me an amount Stripe will never charge" need different copy and different machine codes,
    /// and folding them together is what let a sub-minimum price through to fail at checkout instead.</summary>
    public enum AccessSetOutcome { Ok, NotFound, PriceRequired, PromoConflict, PriceBelowStripeMinimum }

    /// <summary>THE only code permitted to mutate a video's access shape (IsPublic, IncludedInSubscription,
    /// FreeForRegistered) and its one-time price activation. Sets the booleans and creates/deactivates the
    /// price to match the target state, in one operation. A null freeForRegistered leaves it unchanged. The invalid state has no enum value, so the invariant holds by shape
    /// — there is no guard to remember. Same principle as ContentAccessResolver: one authoritative place.</summary>
    public interface IAccessService
    {
        Task<AccessSetOutcome> SetAccessAsync(Guid videoId, AccessState state, OneTimePriceInfo oneTimePrice, bool? freeForRegistered = null);
    }
}
