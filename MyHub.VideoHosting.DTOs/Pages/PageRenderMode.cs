namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>
    /// How a Section Engine page is rendered (page-types redesign, phase 0). Stored on the Page and
    /// chosen in the editor; NOT yet consumed by rendering in phase 0 (fields are additive/inert until
    /// later phases wire the two render targets).
    /// <list type="bullet">
    /// <item><see cref="InAppCsr"/> — React &lt;SectionRenderer&gt; inside the app shell (left nav kept),
    /// on a SPA route. The default. Auto-eligible for the left nav. No SEO (CSR).</item>
    /// <item><see cref="MarketingSsr"/> — "Optimized for SEO &amp; marketing": Razor SSR with marketing
    /// chrome, public, SEO/OG meta. Not in the app nav.</item>
    /// </list>
    /// </summary>
    public enum PageRenderMode
    {
        InAppCsr = 0,
        MarketingSsr = 1,
    }
}
