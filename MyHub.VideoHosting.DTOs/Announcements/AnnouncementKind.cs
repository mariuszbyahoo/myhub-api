using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Announcements
{
    /// <summary>
    /// What an announcement is about. Drives the icon/label the popup shows, nothing else — no behaviour
    /// keys off it, so a new kind is additive.
    ///
    /// <para>
    /// WIRE FORMAT — serialized by NAME, and the attribute is on the TYPE for the same reason KAN-43 put
    /// it there (see DTOs/Settings/CoolingOffMode.cs): Program.cs calls a bare AddControllers(), so MVC
    /// speaks enum ORDINALS in both directions by default while the SPA compares names. KAN-43 shipped a
    /// completely dead admin toggle exactly that way. A type-level attribute travels with the enum into
    /// every host that serializes it, including the TestServer hosts in the unit suite, rather than
    /// depending on a registration in Program.cs the test host does not replicate.
    /// </para>
    /// <para>
    /// NOTE for anyone tempted to "simplify" the four announcement enums into one global
    /// JsonStringEnumConverter on AddControllers(): that is deliberately NOT done, and
    /// SettingsEnumWireFormatTests.An_unattributed_enum_still_serializes_as_an_ordinal fails if someone
    /// tries. Two live reasons, both documented in full on CoolingOffMode: the ClientApp switches over
    /// the bare ORDINALS of StripeConnectAccountStatus and throws in its default branch, and
    /// options.Converters outranks a type-level [JsonConverter], so a global converter would silently
    /// supersede StrictAccessStateConverter and restore the integer acceptance it exists to forbid.
    /// </para>
    /// <para>
    /// allowIntegerValues stays at its default (true). This contract is brand new, so nothing depends on
    /// ordinals — but accepting them costs nothing and keeps the four announcement enums consistent with
    /// CoolingOffMode rather than introducing a second, stricter house rule.
    /// </para>
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<AnnouncementKind>))]
    public enum AnnouncementKind
    {
        /// <summary>Platform release notes — what changed in the product.</summary>
        Release = 0,

        /// <summary>A maintenance window. Usually carries WindowStartUtc/WindowEndUtc.</summary>
        Maintenance = 1
    }
}
