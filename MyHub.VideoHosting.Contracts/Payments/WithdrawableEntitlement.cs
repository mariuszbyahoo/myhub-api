using System;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// The server-side view of an entitlement the withdraw path needs: the dates that decide whether a
    /// withdrawal is still allowed, plus the vendor payment reference to refund.
    /// <para>
    /// Deliberately SEPARATE from <see cref="EntitlementInfo"/>, which is serialized straight to the
    /// browser by EntitlementsController.GetMine — putting <see cref="PaymentReference"/> on that type
    /// would publish every buyer's Stripe PaymentIntent id to the SPA. This type never leaves the server.
    /// </para>
    /// </summary>
    public class WithdrawableEntitlement
    {
        public Guid Id { get; set; }

        /// <summary>Owner, as stored (lowercase AspNetUsers.Id). Compared case-insensitively — the JWT
        /// `nameid` claim arrives UPPER-cased (see EntitlementRepository.HasVideoEntitlement).</summary>
        public string UserId { get; set; } = string.Empty;

        /// <summary>Stripe PaymentIntent id of the payment that granted this entitlement — the SPECIFIC
        /// payment to refund. Never "the customer's latest payment", which could be an unrelated one.</summary>
        public string PaymentReference { get; set; } = string.Empty;

        public DateTime GrantedAtUtc { get; set; }

        /// <summary>When access starts. The withdrawal window is open while UtcNow &lt; this.</summary>
        public DateTime? AccessFromUtc { get; set; }

        /// <summary>NULL = active. Non-null = already withdrawn (a second refund must not happen).</summary>
        public DateTime? WithdrawnAtUtc { get; set; }
    }
}
