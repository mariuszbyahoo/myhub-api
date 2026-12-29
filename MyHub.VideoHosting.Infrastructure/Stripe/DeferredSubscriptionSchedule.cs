using System;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    /// <summary>
    /// The dates of a cooling-off subscription order: when the locally granted access starts and ends,
    /// and when the deferred Stripe subscription's trial ends (its first charge). ⚠ BILLING-REVIEW.
    /// <para>
    /// The buyer has already paid the first period with the order, so the Stripe trial must cover exactly
    /// that period: <see cref="TrialEndUtc"/> is <see cref="EndUtc"/> by construction — not one day
    /// more (KAN-175 / KAN-185: the job used to add its own "beginning of tomorrow" on top).
    /// </para>
    /// </summary>
    public sealed record DeferredSubscriptionSchedule(DateTime StartUtc, DateTime EndUtc)
    {
        public DateTime TrialEndUtc => EndUtc;

        /// <summary>
        /// One paid period of a recurring price, starting at <paramref name="fromUtc"/>. Always positive.
        /// Calendar-aware for month/year (a month from 31 Jan is not 31 days). Unknown or missing
        /// intervals fall back to a month, as the old switch did.
        /// <para>
        /// Replaces <c>DateTime.UtcNow.Subtract(DateTime.UtcNow.AddMonths(n))</c>, which is now - (now + n)
        /// = a NEGATIVE span: month and year prices sent Stripe a trial_end in the past (KAN-175 Finding 2).
        /// </para>
        /// </summary>
        public static TimeSpan TrialFor(string? interval, DateTime fromUtc)
        {
            switch (interval?.Trim().ToLowerInvariant())
            {
                case "year":
                    return fromUtc.AddYears(1) - fromUtc;
                case "week":
                    return TimeSpan.FromDays(7);
                case "day":
                    return TimeSpan.FromDays(1);
                case "month":
                default:
                    return fromUtc.AddMonths(1) - fromUtc;
            }
        }

        /// <summary>
        /// Access starts at the beginning of tomorrow (UTC) plus the cooling-off window and lasts one paid
        /// period of <paramref name="interval"/>. For a month price this is exactly the previous formula
        /// (<c>beginningOfTomorrow.AddMonths(1).AddDays(coolingOffDays)</c>).
        /// </summary>
        public static DeferredSubscriptionSchedule For(string? interval, DateTime nowUtc, int coolingOffDays)
        {
            var beginningOfTomorrow = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1);
            var start = beginningOfTomorrow.AddDays(coolingOffDays);
            var end = beginningOfTomorrow.Add(TrialFor(interval, beginningOfTomorrow)).AddDays(coolingOffDays);
            return new DeferredSubscriptionSchedule(start, end);
        }
    }
}
