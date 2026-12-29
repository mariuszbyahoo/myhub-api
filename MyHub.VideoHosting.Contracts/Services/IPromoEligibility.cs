using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// The promo ↔ pricing invariant, expressed in ONE place: <b>a film with an active one-time price is
    /// NOT eligible to be an /about promo, and a promo film may not be given a one-time price.</b> Both
    /// mutators consult this instead of re-deriving the rule — <c>AboutPromoService.Mark</c> checks
    /// <see cref="HasActiveOneTimePriceAsync"/>; <c>AccessService</c> checks <see cref="IsPromoAsync"/>
    /// before a state change would create a price. Nothing fails silently: each violation is a 409.
    /// </summary>
    public interface IPromoEligibility
    {
        /// <summary>True when the film currently has an active one-time ContentPrice — so it is NOT
        /// eligible to be marked promo.</summary>
        Task<bool> HasActiveOneTimePriceAsync(Guid videoId);

        /// <summary>True when the film is currently an /about promo — so it may NOT be given a one-time
        /// price.</summary>
        Task<bool> IsPromoAsync(Guid videoId);

        /// <summary>True when the film's VIDEO FORMAT precludes an inline carousel player — a VR film needs
        /// the DeoVR handoff and can't inline-play, so it is NOT promo-eligible (independent of price). A
        /// nonexistent film is not blocked here (the mutator reports NotFound). Part of the promo predicate:
        /// CanBePromo = !HasActiveOneTimePrice &amp;&amp; !IsFormatPromoIneligible.</summary>
        Task<bool> IsFormatPromoIneligibleAsync(Guid videoId);
    }
}
