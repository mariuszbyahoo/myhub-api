using System;

namespace MyHub.VideoHosting.DTOs
{
    /// <summary>
    /// Single source of truth for what the subscription date columns MEAN. A user who never subscribed
    /// carries the untouched sentinel default in both columns — Postgres <c>-infinity</c>, read back by
    /// Npgsql as <see cref="DateTime.MinValue"/>. That is NOT a real subscription boundary: an "end date"
    /// before year 500 AD obviously means NO subscription. Every reader (subscriber check, token
    /// re-sync, UI date display) routes through here so the sentinel rule lives in ONE place and can
    /// never be re-implemented inconsistently per call-site.
    /// </summary>
    public static class SubscriptionPolicy
    {
        /// <summary>A real subscription can never start or end before this. Anything below it is the
        /// sentinel default and means "no subscription".</summary>
        public static readonly DateTime Floor = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>True for the untouched default (-infinity / DateTime.MinValue) or any date below the floor.</summary>
        public static bool IsSentinel(DateTime date) => date < Floor;

        /// <summary>
        /// Active = both dates are real (non-sentinel) AND now falls inside the [start, end) window.
        /// A sentinel on either end is treated as "no subscription".
        /// </summary>
        public static bool HasActiveSubscription(DateTime startUtc, DateTime endUtc, DateTime nowUtc)
            => !IsSentinel(startUtc) && !IsSentinel(endUtc) && startUtc < nowUtc && endUtc > nowUtc;
    }
}
