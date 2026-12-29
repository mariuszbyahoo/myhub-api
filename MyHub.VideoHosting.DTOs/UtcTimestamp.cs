using System.Globalization;

namespace MyHub.VideoHosting.DTOs
{
    public static class UtcTimestamp
    {
        /// <summary>
        /// ISO 8601 in UTC with a <c>Z</c> (round-trip format, e.g. <c>2026-12-24T16:05:09.1234567Z</c>), or null for an
        /// unknown value. A value without a kind is taken as UTC, as every stored timestamp is; a local value is converted.
        /// </summary>
        public static string? ToIso(DateTime? value) => value switch
        {
            null => null,
            { Kind: DateTimeKind.Local } local => local.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            { } other => DateTime.SpecifyKind(other, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        };
    }
}
