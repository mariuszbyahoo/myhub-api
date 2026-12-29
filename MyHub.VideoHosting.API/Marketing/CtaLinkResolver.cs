using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.API.Marketing
{
    /// <summary>A resolved CTA anchor: where it points and whether it opens in a new tab.</summary>
    public record CtaLink(string Href, bool IsExternal);

    public interface ICtaLinkResolver
    {
        CtaLink Resolve(Cta cta);

        /// <summary>A typed-in link: an absolute http(s) URL (new tab), a path on this site (made absolute, same tab)
        /// or "#anchor". Null for anything else.</summary>
        CtaLink? Link(string? url);

        /// <summary>An image address usable from the API host: a site path is made absolute. Null when not allowed.</summary>
        string? Image(string? url);
    }

    /// <summary>
    /// Turns a <see cref="Cta"/> (L1 value object) into a concrete link for the server-rendered marketing
    /// page — the L2 wiring. Because the SSR page is served from the API host (api.myhub.com.pl/pages/{slug};
    /// the myhub.com.pl split is L3), Subscribe/Register MUST be ABSOLUTE URLs — a relative "/subscribe"
    /// would resolve against the API host and 404. So:
    ///   Register        -> IAccountLinkBuilder.Register()          ({SpaBaseUrl}/account/register)
    ///   Subscribe       -> {clientBaseUrl}/subscribe                (the SPA subscription route)
    ///                      PaymentMode-aware: with payments OFF (None), Subscribe degrades to Register.
    ///   BookCall        -> Cta.Target, EXTERNAL (new tab)           (a real Calendly link until Calendly
    ///                      ships — formalizes L1's seed behavior; the Calendly feature slots in later
    ///                      WITHOUT touching this engine)
    ///   ExternalUrl     -> Cta.Target, EXTERNAL (new tab)
    ///   ScrollToSection -> #SectionAnchor                           (same-page)
    /// Register/Subscribe navigate in the SAME tab (not external). Hrefs are Razor-encoded at render.
    /// </summary>
    public class CtaLinkResolver : ICtaLinkResolver
    {
        private readonly string _clientBase;
        private readonly string _registerUrl;
        private readonly string _subscribeUrl;
        private readonly bool _paymentsEnabled;

        public CtaLinkResolver(IAccountLinkBuilder accountLinks, string? clientBaseUrl, PaymentMode paymentMode)
        {
            if (accountLinks == null) throw new ArgumentNullException(nameof(accountLinks));
            var clientBase = (clientBaseUrl ?? string.Empty).TrimEnd('/');
            _clientBase = clientBase;
            _registerUrl = accountLinks.Register();
            _subscribeUrl = $"{clientBase}/subscribe";
            _paymentsEnabled = paymentMode != PaymentMode.None;
        }

        public CtaLink Resolve(Cta cta)
        {
            switch (cta.Mode)
            {
                case CtaMode.Register:
                    return new CtaLink(_registerUrl, false);
                case CtaMode.Subscribe:
                    // With payments disabled there is nothing to subscribe to -> degrade to Register.
                    return _paymentsEnabled ? new CtaLink(_subscribeUrl, false) : new CtaLink(_registerUrl, false);
                case CtaMode.BookCall:
                case CtaMode.ExternalUrl:
                    // A draft older than LinkRules may hold a target that is neither a link nor unsafe: leave it as typed.
                    return Link(cta.Target)
                        ?? new CtaLink(string.IsNullOrEmpty(cta.Target) || LinkRules.IsUnsafe(cta.Target) ? "#" : cta.Target, true);
                case CtaMode.ScrollToSection:
                    return new CtaLink("#" + (cta.SectionAnchor ?? string.Empty), false);
                default:
                    return new CtaLink("#", false);
            }
        }

        public CtaLink? Link(string? url)
        {
            if (LinkRules.IsSitePath(url)) return new CtaLink(_clientBase + url, false);
            if (LinkRules.IsHttpUrl(url)) return new CtaLink(url!, true);
            return url?.StartsWith('#') == true && LinkRules.IsAnchor(url[1..]) ? new CtaLink(url, false) : null;
        }

        public string? Image(string? url) =>
            LinkRules.IsSitePath(url) ? _clientBase + url : LinkRules.IsHttpUrl(url) ? url : null;
    }
}
