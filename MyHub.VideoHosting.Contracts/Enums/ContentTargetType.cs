namespace MyHub.VideoHosting.Contracts.Enums
{
    /// <summary>
    /// What a one-time price / entitlement targets. Per the fixed MVP scope: per-video AND
    /// per-collection only — no tiers.
    /// </summary>
    public enum ContentTargetType
    {
        Video = 0,
        Collection = 1
    }
}
