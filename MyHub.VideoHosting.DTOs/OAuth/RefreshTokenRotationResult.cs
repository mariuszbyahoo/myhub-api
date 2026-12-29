namespace MyHub.VideoHosting.DTOs.OAuth
{
    public enum RefreshTokenRotationOutcome
    {
        /// <summary>The presented token was live; <see cref="RefreshTokenRotationResult.Successor"/> is set.</summary>
        Rotated,
        /// <summary>Missing, unknown or expired token. Nothing was changed.</summary>
        Invalid,
        /// <summary>An already-rotated/revoked token was presented (or a concurrent rotation won): the family was revoked.</summary>
        ReuseDetected
    }

    public sealed record RefreshTokenRotationResult(RefreshTokenRotationOutcome Outcome, RefreshTokenDto? Successor = null);
}
