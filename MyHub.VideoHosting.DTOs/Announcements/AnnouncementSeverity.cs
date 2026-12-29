using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// How loudly the popup presents an announcement.
    ///
    /// <para>
    /// The ORDINAL ORDER is load-bearing: /active is ordered by Severity DESCENDING then
    /// PublishFromUtc descending, so <see cref="Warning"/> must sort ABOVE <see cref="Info"/>. Inserting a
    /// new level means picking its ordinal by where it belongs in that ranking, not by appending it.
    /// </para>
    /// <para>Serialized by NAME — see <see cref="AnnouncementKind"/> for the full rationale.</para>
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<AnnouncementSeverity>))]
    public enum AnnouncementSeverity
    {
        /// <summary>Informational. The default.</summary>
        Info = 0,

        /// <summary>Something the reader should act on or plan around (e.g. an imminent outage).</summary>
        Warning = 1
    }
}
