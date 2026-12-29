using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// One page of announcement history. An OBJECT rather than a bare array, because the caller needs
    /// somewhere to read the next cursor from — and unlike /active, which is a complete answer every time,
    /// this list is inherently partial.
    /// </summary>
    public class AnnouncementHistoryPage
    {
        public IReadOnlyList<AnnouncementHistoryItemDto> Items { get; set; } = Array.Empty<AnnouncementHistoryItemDto>();

        /// <summary>
        /// Feed this back as <c>?cursor=</c> for the following page; NULL means this was the last one.
        /// Opaque on purpose — the caller must not parse or construct it, so the encoding can change
        /// without breaking a client that only ever echoes what it was given.
        /// </summary>
        public string? NextCursor { get; set; }
    }
}
