using System.Linq;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Marketing;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Pages;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;

namespace MyHub.VideoHosting.API.Helpers
{
    public interface ISectionRenderer
    {
        /// <summary>Render a published page to a full, server-rendered HTML document (layout + sections).</summary>
        /// <param name="entryNotice">The entry-notice overlay from <see cref="IEntryNoticeRenderer.Render"/>,
        /// emitted verbatim as the first child of &lt;body&gt;; null/empty emits nothing.</param>
        /// <param name="inquiry">The outcome of a plain HTML form post, shown in the form it belongs to.</param>
        Task<string> RenderPageAsync(PublishedPage page, string? entryNotice = null, InquiryFormState? inquiry = null);
    }

    /// <summary>
    /// Renders a <see cref="PublishedPage"/> to HTML by running the Razor view engine OUT OF BAND — the
    /// exact isolated pattern EmailService already uses for email templates. This keeps the SSR seam
    /// off the MVC action pipeline: the app stays on AddControllers() (not AddControllersWithViews()),
    /// so the existing API pipeline (auth, CORS, JSON controllers, routing) is untouched. The same
    /// renderer is reusable server-side for L3's live draft preview.
    ///
    /// Razor auto HTML-encodes author copy, so the marketing output is XSS-safe by construction; the
    /// partials never emit hand-rolled string HTML.
    /// </summary>
    public class SectionRenderer : ISectionRenderer
    {
        private const string RootPage = "/Marketing/Page.cshtml";
        private readonly IRazorViewEngine _viewEngine;
        private readonly ITempDataProvider _tempDataProvider;
        private readonly IServiceProvider _serviceProvider;
        private readonly string? _clientBaseUrl;
        private readonly string? _siteName;
        private readonly string? _showcaseRedirectUrl;
        private readonly string? _apiUrl;
        private readonly string? _clientId;
        private readonly IAccountLinkBuilder _accountLinks;
        private readonly ISettingsService _settings;

        public SectionRenderer(
            IRazorViewEngine viewEngine,
            ITempDataProvider tempDataProvider,
            IServiceProvider serviceProvider,
            IConfiguration configuration,
            IAccountLinkBuilder accountLinks,
            ISettingsService settings)
        {
            _settings = settings;
            _accountLinks = accountLinks ?? throw new ArgumentNullException(nameof(accountLinks));
            _viewEngine = viewEngine;
            _tempDataProvider = tempDataProvider;
            _serviceProvider = serviceProvider;
            // Canonical/og:url use the CLEAN client host (first origin of the ClientUrl CORS list), not the
            // api host this SSR is served from. Site name from WebsiteName (default MyHub).
            _clientBaseUrl = (configuration.GetValue<string>("ClientUrl") ?? string.Empty)
                .Split(new[] { ',', ';' }, System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            _siteName = configuration.GetValue<string>("WebsiteName");
            _showcaseRedirectUrl = configuration.GetValue<string>(MarketingSeoBuilder.ShowcaseRedirectUrlKey);
            // Auth config for the hub (/about) header's CLIENT-SIDE auth probe. Both are per-deploy
            // CONSTANTS (not per-user), so baking them into the SSR HTML keeps it edge-cacheable — the
            // header renders anonymous by default and a client-side fetch to {ApiUrl}/auth/isAuthenticated
            // upgrades it to the account menu after load. Nothing per-user ever enters the cached HTML.
            _apiUrl = configuration.GetValue<string>("ApiUrl");
            _clientId = configuration.GetValue<string>("ClientId");
        }

        public async Task<string> RenderPageAsync(PublishedPage page, string? entryNotice = null, InquiryFormState? inquiry = null)
        {
            var httpContext = new DefaultHttpContext { RequestServices = _serviceProvider };
            var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());

            var viewResult = _viewEngine.GetView("~/", RootPage, false);
            if (viewResult.View == null)
                throw new InvalidOperationException($"Marketing view '{RootPage}' was not found.");

            var viewData = new ViewDataDictionary<PublishedPage>(new EmptyModelMetadataProvider(), new ModelStateDictionary())
            {
                Model = page
            };
            viewData["Title"] = page.Title;
            viewData["MetaDescription"] = page.MetaDescription;
            viewData["OgImageKey"] = page.OgImageKey;
            // Slug drives the layout's hub-vs-flyer split: slug=="about" -> the navigable hub header (with a
            // top-left "← MyHub" back-link + auth menu); any other slug (e.g. showcase) -> a lead-capture
            // flyer with the same "← MyHub" back-link floated top-left. Both back-links target /library.
            viewData["Slug"] = page.Slug;
            // Auth-probe constants for the hub header's client-side script (never per-user).
            viewData["ApiUrl"] = _apiUrl;
            viewData["ClientId"] = _clientId;
            // RR-API-22: the header's account links (Register, Manage, Log out) come from IAccountLinkBuilder:
            // the SPA routes /account/register, /account/manage and /logout.
            // Per-deploy config, not per-user, so the output-cache key is unaffected.
            viewData["AccountRegisterUrl"] = _accountLinks.Register();
            viewData["AccountManageUrl"] = _accountLinks.Manage();
            viewData["AccountLogoutUrl"] = _accountLinks.Logout();
            // Computed SEO/social metadata (canonical, og/twitter image, JSON-LD) for the <head>.
            viewData["Seo"] = MarketingSeoBuilder.Build(page, _clientBaseUrl, _siteName, _showcaseRedirectUrl);
            // KAN-136: the overlay is built (and HTML-encoded) by EntryNoticeRenderer from the REQUEST's
            // cookie and language — this out-of-band context has no request, so the caller passes it in.
            viewData["EntryNotice"] = entryNotice;
            var branding = _settings.Get().Branding;
            viewData["Texts"] = PageTexts.For(branding?.DefaultLanguage);
            viewData["BrandName"] = branding?.SiteName;
            viewData["BrandLogo"] = branding?.LogoUrl;
            viewData["Inquiry"] = inquiry;
            // The instance's own tokens (preset + overrides) win over the layout's defaults, so a page and the SPA agree.
            viewData["BrandStyle"] = PageHtml.BrandStyle(branding?.ThemePreset, branding?.TokenOverrides);

            using var sw = new StringWriter();
            var viewContext = new ViewContext(
                actionContext,
                viewResult.View,
                viewData,
                new TempDataDictionary(httpContext, _tempDataProvider),
                sw,
                new HtmlHelperOptions());

            await viewResult.View.RenderAsync(viewContext);
            return sw.ToString();
        }
    }
}
