using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>Outcome of <see cref="IProcessedStripeEventRepository.TryClaimAsync"/>.</summary>
    public enum StripeEventClaimResult
    {
        /// <summary>This delivery owns the event: process it, then MarkProcessed (or Release on failure).</summary>
        Claimed,
        /// <summary>An earlier delivery already processed the event to completion. Ack without re-running.</summary>
        AlreadyProcessed,
        /// <summary>Another delivery holds a fresh claim and has not finished. Do not proceed.</summary>
        InFlight
    }

    /// <summary>
    /// The webhook consumer's idempotency gate, keyed on the Stripe event id. A UNIQUE key on the id, not
    /// an application-level SELECT-then-INSERT, decides which of two concurrent deliveries wins.
    /// </summary>
    public interface IProcessedStripeEventRepository
    {
        /// <summary>
        /// Inserts a claim row for <paramref name="stripeEventId"/>. When the row already exists, reports
        /// whether it was completed or is still in flight; an unfinished claim older than
        /// <paramref name="staleAfter"/> (its owner crashed mid-processing) is taken over atomically.
        /// </summary>
        Task<StripeEventClaimResult> TryClaimAsync(string stripeEventId, string? rawType, TimeSpan staleAfter, CancellationToken ct = default);

        /// <summary>Stamps the claim as processed, so later deliveries are acked as duplicates.</summary>
        Task MarkProcessedAsync(string stripeEventId, CancellationToken ct = default);

        /// <summary>
        /// Drops an unfinished claim after a failed attempt, so the redelivery (or a manual re-queue from
        /// the dead-letter queue) is allowed to process the event again. A no-op on a processed row.
        /// </summary>
        Task ReleaseAsync(string stripeEventId, CancellationToken ct = default);

        /// <summary>
        /// Whether the event was processed to completion. A cheap pre-check for the reconciliation job, which
        /// lists many already-handled events; it is NOT the gate — <see cref="TryClaimAsync"/> still decides.
        /// </summary>
        Task<bool> IsProcessedAsync(string stripeEventId, CancellationToken ct = default);

        /// <summary>
        /// Runs <paramref name="work"/> as ONE database transaction on the scoped unit of work this gate shares
        /// with the other repositories (KAN-203): the claim, the event's business writes and the mark-processed
        /// either all commit or none do. A failure anywhere — including a crash — leaves no half-applied event
        /// and no orphaned claim, so the redelivery processes it exactly once.
        /// <para>
        /// <paramref name="work"/> may be REPLAYED in full on a transient database failure (the context runs
        /// under a retrying execution strategy), so it must contain only database writes and idempotent
        /// reads/calls. Non-idempotent side effects (e-mails, job scheduling) belong after the commit.
        /// </para>
        /// <para>
        /// A non-relational provider (the unit suite's in-memory store) has no transactions; the work then
        /// runs as-is.
        /// </para>
        /// </summary>
        Task<T> ExecuteAtomicallyAsync<T>(Func<Task<T>> work, CancellationToken ct = default);
    }
}
