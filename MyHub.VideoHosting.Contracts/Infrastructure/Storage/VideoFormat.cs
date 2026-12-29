namespace MyHub.VideoHosting.Contracts.Infrastructure.Storage
{
    /// <summary>
    /// Upload-time video-type declaration (the 2D/VR seam formalised in Phase 4).
    /// Drives which storage provider a video is routed to:
    ///   TwoD -> Cloudflare R2 (implemented, the SFW MVP path),
    ///   VR   -> Bunny (future extension; currently a stub seam).
    /// NOTE: the storage/encoding shape of a video (2D vs VR), distinct from its access flags (IsPublic).
    /// </summary>
    public enum VideoFormat
    {
        TwoD = 0,
        VR = 1
    }
}
