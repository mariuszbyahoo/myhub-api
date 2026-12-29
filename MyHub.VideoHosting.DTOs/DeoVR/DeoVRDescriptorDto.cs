using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.DeoVR
{
    /// <summary>
    /// DeoVR single-video descriptor. <c>path</c> is a signed HTTPS URL to the R2/Worker HLS master
    /// playlist (the same HMAC-signed delivery 2D playback uses); DeoVR streams it adaptively.
    /// Returned by GET /api/videos/{id}/deovr-descriptor?token=...&amp;expires=...
    /// </summary>
    public class DeoVRDescriptorDto
    {
        /// <summary>Signed HTTPS URL to the HLS master playlist (videos/{jobId}/master.m3u8).</summary>
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        /// <summary>Display title shown inside DeoVR.</summary>
        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        /// <summary>Integer identifier required by the DeoVR JSON parser.</summary>
        [JsonPropertyName("id")]
        public int Id { get; set; }

        /// <summary>Video duration in seconds. 0 if unknown.</summary>
        [JsonPropertyName("videoLength")]
        public int VideoLength { get; set; }

        /// <summary>Whether the video is stereoscopic 3D. Source: VideoMetadata.Is3d (fallback: true).</summary>
        [JsonPropertyName("is3d")]
        public bool Is3d { get; set; }

        /// <summary>Projection type: "sphere","dome","flat","fisheye","mkx200","rf52". Source: ScreenType.</summary>
        [JsonPropertyName("screenType")]
        public string ScreenType { get; set; } = string.Empty;

        /// <summary>Stereo layout: "tb" (top-bottom), "sbs" (side-by-side), "off" (mono). Source: StereoMode.</summary>
        [JsonPropertyName("stereoMode")]
        public string StereoMode { get; set; } = string.Empty;

        /// <summary>Poster image URL (public, no token). Optional.</summary>
        [JsonPropertyName("thumbnailUrl")]
        public string? ThumbnailUrl { get; set; }

        /// <summary>
        /// Encoding group. One entry pointing at the signed HLS master — the adaptive ladder itself
        /// selects the quality, so a single HLS source covers every rung. Omitted from JSON when null.
        /// </summary>
        [JsonPropertyName("encodings")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<DeoVREncoding>? Encodings { get; set; }
    }

    public class DeoVRVideoSource
    {
        /// <summary>Nominal resolution height. 0 = adaptive (the HLS master carries every rung).</summary>
        [JsonPropertyName("resolution")]
        public int Resolution { get; set; }

        [JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;
    }

    public class DeoVREncoding
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("videoSources")]
        public List<DeoVRVideoSource> VideoSources { get; set; } = new();
    }
}
