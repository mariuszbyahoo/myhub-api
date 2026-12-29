using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Payments;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>Persists and queries lifetime one-time-purchase entitlements.</summary>
    public interface IEntitlementRepository
    {
        /// <summary>
        /// Grants a lifetime entitlement to a user for a video/collection. Returns the new row id.
        /// <paramref name="accessFromUtc"/> is when the grant STARTS granting access — computed from the
        /// instance's cooling-off mode by CoolingOffPolicy, NOT defaulted here, so the caller can never
        /// accidentally skip the window. <paramref name="consentRecordedUtc"/>/<paramref name="waiverVersion"/>
        /// carry the immediate-delivery waiver evidence and are null unless the buyer waived.
        /// </summary>
        Task<Guid> AddEntitlement(string userId, ContentTargetType targetType, Guid targetId, string stripePriceId,
            string paymentReference, DateTime accessFromUtc, DateTime? consentRecordedUtc = null, string? waiverVersion = null);

        /// <summary>
        /// True if the user has a per-video entitlement for <paramref name="videoId"/>, OR a
        /// per-collection entitlement for the collection that contains it. Per the pinned rule, a
        /// collection entitlement NEVER unlocks a null-collection (default) video, so the collection
        /// check is skipped when the video's CollectionId is null.
        /// Only ACTIVE, STARTED entitlements count: AccessFromUtc &lt;= now AND WithdrawnAtUtc IS NULL —
        /// this is the server-side cooling-off enforcement, so a delayed grant genuinely does not open
        /// the content until the window closes.
        /// </summary>
        Task<bool> HasVideoEntitlement(string userId, Guid videoId);

        /// <summary>All lifetime entitlements the user owns (for the owned-content UI). Case-insensitive userId.</summary>
        Task<IReadOnlyList<EntitlementInfo>> GetUserEntitlements(string userId);

        /// <summary>
        /// Which of <paramref name="videoIds"/> the viewer OWNS — i.e. holds a non-withdrawn entitlement
        /// that covers the video, either directly (TargetType = Video) or through a Collection
        /// entitlement for the collection the video belongs to. Uses the SAME membership rule as
        /// <see cref="HasVideoEntitlement"/> (VideoMetadata.CollectionId; a collection entitlement never
        /// covers a null-collection video), evaluated for the whole batch in one pass — never per-video.
        /// ⚠ DELIBERATELY IGNORES AccessFromUtc. This answers "did they BUY it", not "may they PLAY it":
        /// a DelayedAccess purchase still inside its cooling-off window is owned = true while
        /// <see cref="HasVideoEntitlement"/> (the playback gate) is still false, so the UI can label it
        /// "Purchased" without implying access. This does NOT replace the playback gate.
        /// Empty set for an anonymous/blank userId or an empty batch. Case-insensitive userId.
        /// </summary>
        Task<IReadOnlySet<Guid>> GetOwnedVideoIds(string? userId, IReadOnlyCollection<Guid> videoIds);

        /// <summary>
        /// The entitlement <paramref name="entitlementId"/> IF it belongs to <paramref name="userId"/>,
        /// in the server-only shape the withdraw path needs (carries the PaymentReference). NULL when it
        /// does not exist OR belongs to someone else — the two are deliberately indistinguishable to the
        /// caller, so a stranger's id cannot be probed for existence. Case-insensitive userId (the JWT
        /// `nameid` claim is UPPER-cased; the column is lowercase).
        /// Returns withdrawn rows too — "already withdrawn" is a distinct refusal, not "not found".
        /// </summary>
        Task<WithdrawableEntitlement?> GetOwnedEntitlement(Guid entitlementId, string userId);

        /// <summary>
        /// The entitlement granted by the payment <paramref name="paymentReference"/> (Stripe: PaymentIntent id),
        /// withdrawn rows included. NULL for a blank reference or when no entitlement carries it (a subscription
        /// payment). Server-side only: used by the refund webhook.
        /// </summary>
        Task<WithdrawableEntitlement?> GetByPaymentReference(string? paymentReference);

        /// <summary>
        /// Stamp WithdrawnAtUtc on an entitlement that is still ACTIVE, revoking access while keeping the
        /// row (the purchase history survives and the filtered unique index lets the user legally
        /// re-purchase the same target). Returns FALSE without writing if the row is gone or was already
        /// withdrawn — a concurrent second withdraw must not overwrite the original timestamp. ⚠ BILLING-REVIEW.
        /// </summary>
        Task<bool> MarkWithdrawn(Guid entitlementId, DateTime withdrawnAtUtc);
    }
}
