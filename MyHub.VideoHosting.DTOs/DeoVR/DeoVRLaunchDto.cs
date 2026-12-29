using System;

namespace MyHub.VideoHosting.DTOs.DeoVR
{
    /// <summary>
    /// Returned by GET /api/videos/{id}/deovr-launch — everything the frontend needs to hand a specific
    /// film off to the DeoVR app. SFW forward-port: no trailer / multi-quality / Bunny fields.
    /// </summary>
    public record DeoVRLaunchDto(
        /// <summary>Full HTTPS URL of this film's DeoVR JSON descriptor endpoint, carrying a short-lived
        /// stateless HMAC launch token in the query string.</summary>
        string DeovrJsonUrl,

        /// <summary>Deep-link to open DeoVR directly ("deovr://{DeovrJsonUrl}").</summary>
        string DeeplinkUrl,

        /// <summary>When the launch token expires; the frontend should not cache the response past this.</summary>
        DateTimeOffset ExpiresAt
    );
}
