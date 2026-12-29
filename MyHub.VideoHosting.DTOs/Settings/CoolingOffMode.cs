using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// How this instance honours the statutory withdrawal ("cooling-off") right for ONE-TIME digital
    /// content purchases. Per-instance setting (see MyHubSettingsModel) because the correct answer
    /// depends on where the merchant sells, not on the code. Lives in DTOs (not Contracts.Enums, where
    /// ContentTargetType sits) because Contracts references DTOs, not the other way round.
    ///
    /// <para>
    /// Serialized by NAME on the wire (KAN-43). Program.cs registers a bare AddControllers(), so MVC
    /// speaks enum ORDINALS by default in both directions, while the SPA speaks names: GET /Settings
    /// returned <c>"coolingOffMode": 0</c>, which CoolingOffSection could not match (so the panel
    /// displayed OFF on an instance actually running DelayedAccess), and PUT /Settings answered the
    /// panel's own <c>"DelayedAccess"</c> payload with a 400. The attribute lives on the TYPE, so the
    /// contract travels with the enum into every host that serializes it rather than depending on a
    /// registration in Program.cs that the test host does not replicate.
    /// </para>
    /// <para>
    /// Narrow rather than a global JsonStringEnumConverter on AddControllers(), for two measured
    /// reasons. (1) ClientApp <c>src/components/Account/AuthContext.js:115</c> switches over the BARE
    /// ORDINALS 0/1/2/3 of StripeConnectAccountStatus from GET /stripeAccounts/IsSetUp and THROWS in its
    /// default branch — a global flip to names breaks the Stripe-onboarding gate for every admin, in a
    /// repo that is out of scope here. (2) options.Converters outranks a type-level [JsonConverter] in
    /// System.Text.Json, so a global converter would supersede StrictAccessStateConverter
    /// (DTOs/Films/AccessState.cs) and silently restore the integer acceptance it exists to forbid.
    /// </para>
    /// <para>
    /// allowIntegerValues stays at its default (true): ordinals were the ONLY thing PUT /Settings ever
    /// accepted, so refusing them now would break any operator script written against the old contract.
    /// This change only WIDENS what is accepted. AccessState is strict for a reason that does not apply
    /// here — there the invalid state has no name, whereas all three modes below are valid and named.
    /// </para>
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<CoolingOffMode>))]
    public enum CoolingOffMode
    {
        /// <summary>
        /// The EU-safe option (opt-in, NOT the default): the purchase is recorded immediately but access only unlocks
        /// after CoolingOffDays, so the buyer can still withdraw inside the window without ever having
        /// consumed the content.
        /// </summary>
        DelayedAccess = 0,

        /// <summary>
        /// The buyer explicitly consents to immediate delivery AND acknowledges losing the withdrawal
        /// right (the EU digital-content exception). Access unlocks at once; the consent evidence
        /// (timestamp + waiver version) is recorded on the entitlement.
        /// </summary>
        ImmediateWithWaiver = 1,

        /// <summary>
        /// DEFAULT. Non-EU deployments: no statutory cooling-off at all. Access unlocks at once and no
        /// withdraw UI is offered. The default because most instances sell outside the EU; an owner who
        /// sells to EU consumers opts into one of the modes above from the admin panel.
        /// </summary>
        None = 2
    }
}
