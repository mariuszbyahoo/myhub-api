using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// WHO an announcement is addressed to. Enforced server-side on both GET /api/announcements/active and
    /// POST /api/announcements/{id}/dismiss — the audience is an access rule, not a display hint, so a
    /// caller can neither read nor dismiss a row addressed to someone else.
    ///
    /// <para>
    /// v1 announcements are all <see cref="AdminOnly"/>: this channel is the VENDOR talking to the
    /// instance owner (platform release notes, maintenance windows), not the creator talking to their
    /// viewers. The other two values exist because the latter case is coming, and shipping the column
    /// now is free while retrofitting an audience onto rows that already exist is not.
    /// </para>
    /// <para>Serialized by NAME — see <see cref="AnnouncementKind"/> for the full rationale.</para>
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<AnnouncementAudience>))]
    public enum AnnouncementAudience
    {
        /// <summary>Any AUTHENTICATED user. There is no anonymous announcement surface at all.</summary>
        Everyone = 0,

        /// <summary>
        /// Callers who currently hold paid access — an open subscription window OR at least one active,
        /// started entitlement. Both count: "subscriber" and "bought one film outright" are the same
        /// person from this channel's point of view, and a one-time buyer is not a lesser customer.
        /// </summary>
        Subscribers = 1,

        /// <summary>
        /// The instance owner. THE DEFAULT for a seeded <c>.changes</c> file that omits the key: an
        /// announcement that leaks to viewers is a worse failure than one nobody sees, so the narrowest
        /// audience is the safe default rather than the widest.
        /// </summary>
        AdminOnly = 2
    }
}
