using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Films
{
    /// <summary>Binds AccessState from its NAME only ("Free"|"Subscribe"|"Vod"|"SubscribeOrVod").
    /// allowIntegerValues:false means a bare number (or any unknown name) fails deserialization → the
    /// endpoint 400s instead of silently coercing. The whole point of the named enum is that the invalid
    /// state has no name; letting a 0/1/2/3 slip through the wire would erode that. Scoped to AccessState
    /// (a request-only type, never in a response), so no global converter and no impact on the numeric
    /// enum serialization other DTOs rely on.</summary>
    public sealed class StrictAccessStateConverter : JsonStringEnumConverter<AccessState>
    {
        public StrictAccessStateConverter() : base(namingPolicy: null, allowIntegerValues: false) { }
    }

    /// <summary>The four VALID access states of a video. The invalid combination (gated, not in the
    /// subscription, no one-time price — accessible to nobody but an admin) has NO enum value, so it is
    /// unrepresentable: nobody can request it. The state maps to the row shape (IsPublic,
    /// IncludedInSubscription) plus whether an active ContentPrice exists.</summary>
    [JsonConverter(typeof(StrictAccessStateConverter))]
    public enum AccessState
    {
        Free,            // IsPublic = true
        Subscribe,       // gated, in subscription, no price
        Vod,             // gated, NOT in subscription, has a one-time price
        SubscribeOrVod   // gated, in subscription, has a one-time price
    }

    /// <summary>Body of PUT /Films/{id}/access.</summary>
    public class SetAccessRequest
    {
        public AccessState State { get; set; }
        /// <summary>Nullable so Free/Subscribe (no price) pass model validation — a non-nullable reference
        /// type is implicitly [Required] under NRT, which 400s every priceless state. Conditionally
        /// required for Vod/SubscribeOrVod without an existing price; the service enforces that (returns
        /// PriceRequired), NOT MVC's blanket required check.</summary>
        public OneTimePriceInfo? OneTimePrice { get; set; }
        /// <summary>"Free for registered users": any authenticated user may watch the (gated) video.
        /// Orthogonal to State — it widens access, never narrows it, so it cannot produce the invalid state.
        /// Nullable so an older client that omits it leaves the stored value unchanged.</summary>
        public bool? FreeForRegistered { get; set; }
    }
}
