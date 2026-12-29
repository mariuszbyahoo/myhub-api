using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// Which web-analytics provider this instance runs. Per-instance setting (see MyHubSettingsModel),
    /// because the answer depends on what the operator self-hosts, not on the code. Lives in DTOs next to
    /// <see cref="CoolingOffMode"/> for the same reason: Contracts references DTOs, not the reverse.
    ///
    /// <para>
    /// Serialized by NAME on the wire, and the attribute is on the TYPE — this is the KAN-43 precedent
    /// followed deliberately. Program.cs registers a bare AddControllers(), so MVC speaks enum ORDINALS in
    /// both directions by default while the SPA compares names: without this attribute GET /Settings would
    /// answer <c>"webAnalyticsMode": 0</c> (which the admin panel cannot match, so it renders OFF on an
    /// instance actually running Umami) and PUT /Settings would answer the panel's own <c>"Umami"</c>
    /// payload with a 400. Type-level, so the contract travels with the enum into every host that
    /// serializes it rather than depending on a Program.cs registration the test host does not replicate.
    /// A GLOBAL JsonStringEnumConverter is NOT the fix — see CoolingOffMode for the two measured reasons
    /// (AuthContext.js switches over bare ordinals; options.Converters outranks StrictAccessStateConverter).
    /// </para>
    /// <para>
    /// Only the providers that actually exist are members. GA4 and Plausible are reserved in the design but
    /// have no provider behind them, and an enum value that resolves to nothing is a trap: it would be
    /// selectable in the admin panel, pass validation, and then silently emit no beacon.
    /// </para>
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<WebAnalyticsMode>))]
    public enum WebAnalyticsMode
    {
        /// <summary>
        /// DEFAULT. No analytics at all: no beacon, no third-party script, no behaviour change. A fresh
        /// instance — and any instance that never touched this setting — reads None. This is the KAN-37
        /// lesson (cooling-off shipped defaulting ON and had to be flipped to opt-in) applied up front:
        /// provisioning sets Umami explicitly later, the code default stays None.
        /// </summary>
        None = 0,

        /// <summary>
        /// Self-hosted Umami. The instance owner supplies the bare host and the website UUID; the SPA
        /// injects the beacon at runtime from GET /Settings/public (milestone B — nothing in this
        /// milestone emits a tag).
        /// </summary>
        Umami = 1
    }
}
