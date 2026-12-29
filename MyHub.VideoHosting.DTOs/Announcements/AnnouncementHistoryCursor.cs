using System;
using System.Text;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// The opaque <c>cursor</c> of GET /api/announcements/history: the last seen
    /// (PublishFromUtc, Id) pair, base64url-encoded.
    ///
    /// <para>
    /// KEYSET, not an offset. The list is ordered PublishFromUtc DESC then Id DESC, and the cursor names
    /// the exact row the previous page ended on, so an announcement published between two requests
    /// cannot shift the window and make the reader skip a row or see one twice. An OFFSET would.
    /// </para>
    /// <para>
    /// Base64URL specifically (<c>-</c>/<c>_</c>, no <c>=</c> padding): the value travels in a query
    /// string, and plain base64's <c>+</c> and <c>=</c> survive one round trip only if every hop encodes
    /// them correctly. Not worth finding out which hop does not.
    /// </para>
    /// <para>
    /// Opaque means opaque: this is not signed or encrypted, and it does not need to be. It carries a
    /// publish timestamp and an announcement id the caller was just handed in the same response, so
    /// forging one reveals nothing — the audience filter is applied to every page regardless of what the
    /// cursor says.
    /// </para>
    /// </summary>
    public static class AnnouncementHistoryCursor
    {
        public static string Encode(DateTime publishFromUtc, Guid id)
            => ToBase64Url(Encoding.UTF8.GetBytes($"{publishFromUtc.Ticks}:{id:N}"));

        /// <summary>
        /// FALSE for anything that is not a cursor this class produced — truncated, re-encoded by an
        /// over-helpful client, or hand-written. The caller answers that with a 400 rather than silently
        /// serving page one, which would look to a paging client like an endless list.
        /// </summary>
        public static bool TryDecode(string? value, out DateTime publishFromUtc, out Guid id)
        {
            publishFromUtc = default;
            id = default;
            if (string.IsNullOrWhiteSpace(value)) return false;

            byte[] bytes;
            try
            {
                bytes = FromBase64Url(value!);
            }
            catch (FormatException)
            {
                return false;
            }

            var parts = Encoding.UTF8.GetString(bytes).Split(':');
            if (parts.Length != 2) return false;
            if (!long.TryParse(parts[0], out var ticks)) return false;
            if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return false;
            if (!Guid.TryParseExact(parts[1], "N", out id)) return false;

            // UTC kind explicitly: the value goes back into an EF comparison against a
            // `timestamp with time zone` column, and Npgsql rejects a parameter of Unspecified kind.
            publishFromUtc = new DateTime(ticks, DateTimeKind.Utc);
            return true;
        }

        private static string ToBase64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] FromBase64Url(string value)
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
                // A length of 1 mod 4 is not valid base64 at all; let Convert reject it.
            }
            return Convert.FromBase64String(padded);
        }
    }
}
