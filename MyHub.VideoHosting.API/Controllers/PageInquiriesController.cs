using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.API.Marketing;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Receives the internal inquiry form of a published page. Anonymous, limited per IP. The form is checked against the
    /// section as published, never against what the sender claims. JSON comes from the SPA, a form post from the
    /// server-rendered page, which gets the page back with the errors or the thank-you text.
    /// </summary>
    [ApiController]
    [Route("pages/{slug}/inquiries")]
    [EnableRateLimiting(RateLimitingExtensions.PageInquiry)]
    [RequestSizeLimit(64 * 1024)]
    public class PageInquiriesController : ControllerBase
    {
        private readonly IPageService _pages;
        private readonly IPageInquiryRepository _inquiries;
        private readonly ISectionRenderer _renderer;
        private readonly IEntryNoticeRenderer _entryNotice;
        private readonly IAccountEmailDispatcher _mail;
        private readonly ISettingsService _settings;
        private readonly IConfiguration _configuration;
        private readonly ILogger<PageInquiriesController> _logger;

        public PageInquiriesController(IPageService pages, IPageInquiryRepository inquiries, ISectionRenderer renderer,
            IEntryNoticeRenderer entryNotice, IAccountEmailDispatcher mail, ISettingsService settings, IConfiguration configuration,
            ILogger<PageInquiriesController> logger)
        {
            _pages = pages;
            _inquiries = inquiries;
            _renderer = renderer;
            _entryNotice = entryNotice;
            _mail = mail;
            _settings = settings;
            _configuration = configuration;
            _logger = logger;
        }

        // 204 sent, 400 { errors: { field: code } }, 404 no such internal form.
        [HttpPost]
        [Consumes("application/json")]
        public async Task<IActionResult> PostJson(string slug, [FromBody] InquirySubmission body)
        {
            var (form, page) = await Find(slug, body.SectionId);
            if (form == null) return NotFound();
            var errors = await Accept(page!, form, body);
            if (errors == null) return NotFound();
            return errors.Count == 0 ? NoContent() : BadRequest(new { errors });
        }

        [HttpPost]
        [Consumes("application/x-www-form-urlencoded")]
        public async Task<IActionResult> PostForm(string slug, [FromForm] InquirySubmission body)
        {
            var (form, page) = await Find(slug, body.SectionId);
            if (form == null) return NotFound();
            var errors = await Accept(page!, form, body);
            if (errors == null) return NotFound();
            Response.Headers.CacheControl = "no-store";
            if (errors.Count > 0) Response.StatusCode = 400;
            var html = await _renderer.RenderPageAsync(page!, _entryNotice.IsEnabled() ? _entryNotice.Render(Request) : null,
                new InquiryFormState(form.AnchorId!, errors.Count == 0, body, errors));
            return Content(html, "text/html; charset=utf-8");
        }

        private async Task<(InquiryFormSection? Form, PublishedPage? Page)> Find(string slug, string? sectionId)
        {
            var page = await _pages.GetPublishedBySlug(slug);
            var form = (page == null ? Enumerable.Empty<InquiryFormSection>() : SectionTree.Flatten(page.Sections).OfType<InquiryFormSection>())
                .FirstOrDefault(s => s.Mode == InquiryMode.Internal && s.AnchorId != null && s.AnchorId == sectionId);
            return (form, page);
        }

        /// <summary>Errors by field (empty = accepted), or null when the page disappeared meanwhile.</summary>
        private async Task<Dictionary<string, string>?> Accept(PublishedPage page, InquiryFormSection form, InquirySubmission sent)
        {
            // A bot filled the hidden field in: it is told all went well and nothing happens.
            if (!string.IsNullOrEmpty(sent.Website)) return new();

            var (values, errors) = InquiryRules.Validate(form, sent);
            if (errors.Count > 0) return errors;
            if (!await _inquiries.Add(page.Slug, form.AnchorId!, values, HttpContext.RequestAborted)) return null;
            await Notify(page, form, values);
            return errors;
        }

        private async Task Notify(PublishedPage page, InquiryFormSection form, Dictionary<string, string> values)
        {
            var owner = _configuration["AdminEmail"];
            if (string.IsNullOrWhiteSpace(owner))
            {
                _logger.LogError("AdminEmail is not configured: no mail sent for an inquiry on page {Slug}. It is stored.", page.Slug);
                return;
            }
            var branding = _settings.Get().Branding;
            var texts = PageTexts.For(branding?.DefaultLanguage);
            var site = branding?.SiteName ?? _configuration["WebsiteName"] ?? "MyHub";
            var lines = InquiryRules.Fields(form).Where(f => values.ContainsKey(f.Name)).Select(f => $"{f.Config.Label}: {values[f.Name]}");
            var body = string.Join("\n", lines);
            await _mail.DispatchAsync("page-inquiry", email => email.SendEmailAsync(
                owner, texts.MailSubject.Replace("{page}", page.Title), texts.MailIntro.Replace("{page}", page.Title), body, site));
        }
    }
}
