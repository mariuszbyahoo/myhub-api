using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// Exercising the statutory withdrawal right against a ONE-TIME content purchase: check the
    /// instance's cooling-off configuration and the entitlement's window, refund the SPECIFIC payment,
    /// then revoke access. Lives behind an interface (not in the controller) because the ordering of
    /// those steps IS the money-safety rule and has to be unit-testable without HTTP. ⚠ BILLING-REVIEW.
    /// </summary>
    public interface IWithdrawalService
    {
        /// <summary>
        /// Withdraw from the one-time purchase recorded by <paramref name="entitlementId"/> on behalf of
        /// <paramref name="userId"/> (the VALIDATED principal — an entitlement owned by anyone else is
        /// reported as not found, never acted on).
        /// <para>
        /// Order is deliberate and must not be reshuffled: mode gate → ownership → already-withdrawn →
        /// window → refund → mark withdrawn. The refund is the last thing that can fail, and a failed
        /// refund leaves WithdrawnAtUtc NULL, so the buyer never loses access without being paid back.
        /// </para>
        /// Never throws for a business refusal — every refusal comes back as a <see cref="WithdrawalResult"/>.
        /// </summary>
        Task<WithdrawalResult> WithdrawFromPurchase(string userId, Guid entitlementId);
    }
}
