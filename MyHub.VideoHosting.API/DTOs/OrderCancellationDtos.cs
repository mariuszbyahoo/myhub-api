using System;

namespace MyHub.VideoHosting.API.DTOs
{
    /// <summary>
    /// Body of POST /Users/OrderCancellation. The body — and the id inside it — are OPTIONAL, and that
    /// optionality is the routing switch between the endpoint's two jobs:
    /// <list type="bullet">
    /// <item>WITH an <see cref="EntitlementId"/> → withdraw from that ONE-TIME content purchase.</item>
    /// <item>WITHOUT one (no body at all, the pre-existing call) → cancel the pending cooling-off
    /// SUBSCRIPTION order, exactly as before.</item>
    /// </list>
    /// An id is required for the one-time path because a buyer can own several entitlements and the
    /// refund targets one specific payment; there is no "the" purchase to infer.
    /// </summary>
    public class OrderCancellationRequestDto
    {
        /// <summary>The entitlement to withdraw from (Entitlement.Id, as returned by GET /Entitlements/mine).</summary>
        public Guid? EntitlementId { get; set; }
    }

    /// <summary>
    /// Response of POST /Users/OrderCancellation, on EVERY path including the refusals. Replaces the
    /// bare bool the endpoint used to return, which could not tell "we refused" from "we crashed".
    /// </summary>
    /// <param name="Success">True only when the cancellation/withdrawal actually completed.</param>
    /// <param name="Code">Stable machine-readable code the SPA branches on — never a localized string.</param>
    /// <param name="Message">Human-readable detail for logs / a fallback message.</param>
    /// <param name="EntitlementId">Echoed back on the one-time path so a client with several in flight can correlate.</param>
    /// <param name="WithdrawnAtUtc">When access was revoked; null on every non-success path.</param>
    public record OrderCancellationResponseDto(
        bool Success,
        string Code,
        string Message,
        Guid? EntitlementId = null,
        DateTime? WithdrawnAtUtc = null);
}
