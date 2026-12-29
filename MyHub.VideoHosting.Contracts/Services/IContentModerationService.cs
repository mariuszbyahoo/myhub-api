using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>
    /// Outcome of a moderation check. <see cref="FlaggedCategories"/> is empty when <see cref="IsAllowed"/> is true.
    /// <see cref="FailedOpen"/> is true when the content was allowed only because the provider could not be
    /// reached / answered with an error after retries (i.e. it was NOT actually moderated) — the caller logs
    /// a Warning with the resulting comment id so unmoderated comments can be found later.
    /// </summary>
    public record ModerationResult(bool IsAllowed, IReadOnlyList<string> FlaggedCategories, bool FailedOpen = false);

    /// <summary>
    /// Wraps an external content-moderation API.
    /// Implementations MUST fail open (return IsAllowed = true) on transport errors so an upstream outage
    /// does not silently block all user submissions. Implementations MUST NOT log the content body — only
    /// metadata (userId, flagged categories).
    /// </summary>
    /// <summary>
    /// Operational state of the moderation seam, for the admin UI. <see cref="Status"/> is "active" or
    /// "inactive"; <see cref="Reason"/> is null when active, else "no-key" | "key-rejected" | "unreachable".
    ///
    /// <para>This exists because the seam FAILS OPEN by design: a missing or rejected key does not break
    /// commenting, it silently stops moderating. Without a live probe the admin UI could only guess, and a
    /// guess that says "protected" when nothing is moderating is worse than no indicator at all.</para>
    /// </summary>
    public record ModerationStatus(string Status, string? Reason, string Model)
    {
        public const string Active = "active";
        public const string Inactive = "inactive";
        public const string ReasonNoKey = "no-key";
        public const string ReasonKeyRejected = "key-rejected";
        public const string ReasonUnreachable = "unreachable";

        /// <summary>
        /// Whether a moderation API key is CONFIGURED — the red/green the admin badge binds to
        /// (owner decision, 2026-08-05: "RED when no key is configured, GREEN when it is").
        ///
        /// <para>Deliberately NOT a synonym for <see cref="Status"/>. A key that IS configured but whose
        /// provider is momentarily down reports <c>inactive</c> + <c>unreachable</c> and yet stays
        /// <c>Configured</c>: an outage is not a misconfiguration, and a red badge would send the admin
        /// hunting for a key that is already wired. Derived from <see cref="Reason"/> instead of stored
        /// alongside it, so the flag and the reason code cannot drift apart.</para>
        /// </summary>
        public bool Configured => Reason != ReasonNoKey;
    }

    public interface IContentModerationService
    {
        Task<ModerationResult> CheckAsync(string content, CancellationToken ct = default);

        /// <summary>
        /// Live health of the seam: key present AND a benign probe accepted by the provider. Result is
        /// cached briefly so opening the admin panel does not hit the provider on every render.
        /// </summary>
        Task<ModerationStatus> GetStatusAsync(CancellationToken ct = default);

        /// <summary>
        /// Health of a CANDIDATE key that has not been stored yet, so an admin write can refuse a key the
        /// provider rejects instead of persisting it and letting the badge go green on save and red on the
        /// next poll. Must not read or write the status cache.
        /// </summary>
        Task<ModerationStatus> ProbeKeyAsync(string apiKey, CancellationToken ct = default);

        /// <summary>
        /// Drops any cached status so the next <see cref="GetStatusAsync"/> re-probes. Called after the
        /// instance's key changes.
        /// </summary>
        void InvalidateStatusCache();
    }
}
