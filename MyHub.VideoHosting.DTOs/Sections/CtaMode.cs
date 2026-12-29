namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// What a call-to-action DOES. This is the pivot that makes "one engine, both audiences" true:
    /// a viewer-facing landing uses <see cref="Subscribe"/>/<see cref="Register"/> (creator converts
    /// viewers) while MyHub's own showcase uses <see cref="BookCall"/> (Mariusz sells MyHub). Only the
    /// content + this mode differ. L1 RENDERS every mode as a plain link; the real Subscribe/Register/
    /// BookCall wiring (PaymentMode-aware, Calendly-gated) lands in L2.
    /// </summary>
    public enum CtaMode
    {
        Subscribe,
        Register,
        BookCall,
        ExternalUrl,
        ScrollToSection
    }
}
