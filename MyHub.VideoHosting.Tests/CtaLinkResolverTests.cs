using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Marketing;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.DTOs.Sections;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    // L2 CTA wiring: each CtaMode resolves to the right concrete link, and Subscribe is PaymentMode-aware
    // (degrades to Register when payments are off). Subscribe/Register are ABSOLUTE (the SSR page serves
    // from the API host, so a relative /subscribe would 404).
    public class CtaLinkResolverTests
    {
        private const string ClientBase = "https://myhub.com.pl";
        private const string RegisterUrl = ClientBase + "/account/register";
        private const string SubscribeUrl = ClientBase + "/subscribe";

        // RR-API-22: Register comes from IAccountLinkBuilder (the SPA register route).
        private static IAccountLinkBuilder Links() => new AccountLinkBuilder(new AuthOptions { SpaBaseUrl = ClientBase });

        private static CtaLinkResolver Resolver(PaymentMode mode = PaymentMode.Standalone) => new(Links(), ClientBase, mode);

        [Fact]
        public void Register_points_at_the_absolute_spa_register_url()
        {
            var link = Resolver().Resolve(new Cta { Mode = CtaMode.Register, Label = "Sign up" });
            Assert.Equal(RegisterUrl, link.Href);
            Assert.False(link.IsExternal); // same-tab navigation
        }

        [Fact]
        public void Subscribe_points_at_the_client_host_subscribe_route_when_payments_enabled()
        {
            var link = Resolver(PaymentMode.Standalone).Resolve(new Cta { Mode = CtaMode.Subscribe });
            Assert.Equal(SubscribeUrl, link.Href);
            Assert.False(link.IsExternal);
        }

        [Fact]
        public void Subscribe_degrades_to_register_when_payment_mode_is_none()
        {
            var link = Resolver(PaymentMode.None).Resolve(new Cta { Mode = CtaMode.Subscribe });
            Assert.Equal(RegisterUrl, link.Href); // nothing to subscribe to -> Register
            Assert.False(link.IsExternal);
        }

        [Fact]
        public void Connect_mode_still_treats_subscribe_as_payments_enabled()
        {
            var link = Resolver(PaymentMode.Connect).Resolve(new Cta { Mode = CtaMode.Subscribe });
            Assert.Equal(SubscribeUrl, link.Href);
        }

        [Fact]
        public void BookCall_is_the_external_target_in_a_new_tab()
        {
            var link = Resolver().Resolve(new Cta { Mode = CtaMode.BookCall, Target = "https://calendly.com/x" });
            Assert.Equal("https://calendly.com/x", link.Href);
            Assert.True(link.IsExternal); // -> target=_blank
        }

        [Fact]
        public void ExternalUrl_is_the_external_target()
        {
            var link = Resolver().Resolve(new Cta { Mode = CtaMode.ExternalUrl, Target = "https://example.com" });
            Assert.Equal("https://example.com", link.Href);
            Assert.True(link.IsExternal);
        }

        [Fact]
        public void ScrollToSection_is_a_same_page_anchor()
        {
            var link = Resolver().Resolve(new Cta { Mode = CtaMode.ScrollToSection, SectionAnchor = "plans" });
            Assert.Equal("#plans", link.Href);
            Assert.False(link.IsExternal);
        }

        [Fact]
        public void Trailing_slashes_in_config_do_not_double_up()
        {
            var link = new CtaLinkResolver(Links(), ClientBase + "/", PaymentMode.Standalone)
                .Resolve(new Cta { Mode = CtaMode.Subscribe });
            Assert.Equal(SubscribeUrl, link.Href);
        }

        [Fact]
        public void A_path_on_this_site_is_absolute_and_opens_in_the_same_tab()
        {
            Assert.Equal(new CtaLink(ClientBase + "/library", false), Resolver().Resolve(new Cta { Mode = CtaMode.ExternalUrl, Target = "/library" }));
            Assert.Equal(new CtaLink(ClientBase + "/p/x", false), Resolver().Link("/p/x"));
            Assert.Equal(ClientBase + "/brand/a.jpg", Resolver().Image("/brand/a.jpg"));
        }

        [Theory]
        [InlineData("javascript:alert(1)")]
        [InlineData("//evil.example")]
        [InlineData("#Bad Anchor")]
        [InlineData("")]
        [InlineData(null)]
        public void Other_links_are_not_links(string? url) => Assert.Null(Resolver().Link(url));

        [Fact]
        public void An_unsafe_target_in_an_old_document_goes_nowhere() =>
            Assert.Equal("#", Resolver().Resolve(new Cta { Mode = CtaMode.ExternalUrl, Target = "java\nscript:alert(1)" }).Href);
    }
}
