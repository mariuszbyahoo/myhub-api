using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// Where a row came from. PROVENANCE, not a permission: a seeded row is fully editable and deletable
    /// by an admin. The one thing it does gate is slug immutability — a seeded row's Slug is the key the
    /// startup seeder's idempotency is measured against (AnnouncementSeedLog), so letting an edit rename
    /// it would make the next container restart insert the announcement a second time under the old slug.
    ///
    /// <para>Serialized by NAME — see <see cref="AnnouncementKind"/> for the full rationale.</para>
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<AnnouncementSource>))]
    public enum AnnouncementSource
    {
        /// <summary>Inserted at startup from a <c>.changes/*.md</c> file shipped in the image.</summary>
        Seeded = 0,

        /// <summary>Created by an admin through /api/admin/announcements.</summary>
        Admin = 1
    }
}
