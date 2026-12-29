using System.ComponentModel.DataAnnotations;

namespace MyHub.VideoHosting.DTOs.Films
{
    /// <summary>Body of PUT /me/progress/{videoId} (KAN-162).</summary>
    public class SaveProgressRequestDto
    {
        /// <summary>
        /// The player's current position in seconds. Fractions are accepted and floored to whole seconds; the value
        /// is clamped to [0, durationSeconds] server-side. Required.
        /// </summary>
        [Required]
        public double? PositionSeconds { get; set; }
    }
}
