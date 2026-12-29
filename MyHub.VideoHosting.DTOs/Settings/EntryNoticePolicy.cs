using MyHub.VideoHosting.DTOs.Localization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MyHub.VideoHosting.DTOs.Settings
{
    /// <summary>
    /// The entry-notice rules in ONE place: what a notice body may contain, where declining may send a
    /// visitor, and when a notice is complete enough to switch on. Pure functions over the settings model —
    /// no HTTP, no DB — mirroring the <see cref="BrandingPolicy"/> shape.
    ///
    /// <para>
    /// ⚠ A SECURITY BOUNDARY, not form hygiene: the notice is admin-supplied text shown to every anonymous
    /// visitor. The body is PLAIN TEXT (paragraphs separated by blank lines), which removes the whole
    /// sanitisation problem — markup is refused outright rather than whitelisted, so the client never has a
    /// reason to reach for innerHTML. The decline redirect is refused unless it is an https:// URL or a
    /// rooted relative path, so <c>javascript:</c>, <c>data:</c> and protocol-relative <c>//host</c> forms
    /// can never become a link.
    /// </para>
    /// </summary>
    public static class EntryNoticePolicy
    {
        /// <summary>Machine-readable 400 code for a body carrying markup, control characters or excessive
        /// length. The admin SPA maps <c>body.code</c> to field copy, so these strings are a CONTRACT.</summary>
        public const string BodyInvalidCode = "entrynotice-body-invalid";

        /// <summary>Machine-readable 400 code for a decline redirect that is neither an https:// URL nor a
        /// rooted relative path.</summary>
        public const string RedirectInvalidCode = "entrynotice-redirect-invalid";

        /// <summary>Machine-readable 400 code for an ENABLED notice that leaves a configured language empty
        /// in its title, body or button labels.</summary>
        public const string TranslationIncompleteCode = "entrynotice-translation-incomplete";

        /// <summary>Longest body accepted, per language. A notice is a screenful, not a document.</summary>
        public const int MaxBodyLength = 20000;

        /// <summary>Longest decline redirect accepted.</summary>
        public const int MaxRedirectUrlLength = 2048;

        // Anything that opens a tag, a comment, a doctype or a processing instruction. A bare "<" followed by
        // a space or a digit ("a < b", "<3") is ordinary prose and stays allowed.
        private static readonly Regex Markup = new(
            @"<\s*[A-Za-z!/?]",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // A rooted relative path, but NOT "//host" or "/\host" (both protocol-relative — a third-party origin
        // in disguise), and only URL-safe characters.
        private static readonly Regex RelativePath = new(
            @"^/(?![/\\])[A-Za-z0-9\-._~/%?=&+#]*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex SafeAbsoluteUrl = new(
            @"^https://[A-Za-z0-9\-._~/%?=&+:#]+$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Validates the entry-notice slice on the WRITE path. Returns the machine-readable error code, or
        /// null when the slice is acceptable. Nothing is coerced — an operator must see the refusal.
        /// </summary>
        public static string? Validate(MyHubSettingsModel model)
        {
            // An absent slice is the default (disabled) slice: every existing admin panel PUTs a model that
            // predates the entry notice, and it must keep saving.
            var notice = model?.EntryNotice;
            if (notice == null) return null;

            if (notice.Body != null && notice.Body.Values.Any(v => !IsValidBody(v))) return BodyInvalidCode;
            if (!IsValidRedirectUrl(notice.DeclineRedirectUrl)) return RedirectInvalidCode;

            // Completeness only binds a notice that is switched ON: a disabled one is a draft, and an admin
            // must be able to save it half-written.
            if (notice.Enabled && !IsComplete(notice, LanguagePolicy.SupportedLanguages(model)))
                return TranslationIncompleteCode;

            return null;
        }

        /// <summary>
        /// TRUE when <paramref name="body"/> is acceptable plain text: unset, or within
        /// <see cref="MaxBodyLength"/>, free of control characters other than line breaks and tabs, and free
        /// of anything that opens an HTML tag.
        /// </summary>
        public static bool IsValidBody(string? body)
        {
            if (string.IsNullOrEmpty(body)) return true;
            if (body.Length > MaxBodyLength) return false;
            if (body.Any(c => char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')) return false;
            return !Markup.IsMatch(body);
        }

        /// <summary>
        /// TRUE when <paramref name="url"/> is unset, a rooted relative path, or an absolute https:// URL
        /// without credentials. Everything else — <c>javascript:</c>, <c>data:</c>, <c>http:</c>,
        /// <c>//host</c> — is refused.
        /// </summary>
        public static bool IsValidRedirectUrl(string? url)
        {
            if (url == null || url.Length == 0) return true; // unset — the client's bare decline page
            if (url.Length > MaxRedirectUrlLength) return false;
            if (RelativePath.IsMatch(url)) return true;

            if (!SafeAbsoluteUrl.IsMatch(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var target)) return false;
            if (!string.IsNullOrWhiteSpace(target.UserInfo)) return false;
            return !string.IsNullOrEmpty(target.Host);
        }

        /// <summary>
        /// TRUE when the title, body and acknowledge label carry text in every one of
        /// <paramref name="languages"/> — and so does the decline label, if one is set.
        /// </summary>
        public static bool IsComplete(EntryNoticeModel notice, IReadOnlyList<string> languages)
        {
            bool Full(LocalizedText? text) => text != null && languages.All(text.Has);

            if (!Full(notice.Title) || !Full(notice.Body) || !Full(notice.AcknowledgeLabel)) return false;
            // An absent decline label hides the button — that is a choice, not a missing translation.
            return notice.DeclineLabel == null || notice.DeclineLabel.IsEmpty || Full(notice.DeclineLabel);
        }

        /// <summary>
        /// The entry notice as it may be served ANONYMOUSLY. Defensive rather than redundant with
        /// <see cref="Validate"/>: the settings blob is jsonb that an operator can hand-edit and provisioning
        /// writes directly, so an unsafe body or redirect is reachable without passing the controller. A body
        /// translation that would fail validation is DROPPED and an unsafe redirect falls back to the bare
        /// decline page. A DISABLED notice projects only its switch and version — its draft text stays private.
        /// </summary>
        public static EntryNoticeModel ForPublic(EntryNoticeModel? notice)
        {
            if (notice == null || !notice.Enabled)
                return new EntryNoticeModel { Enabled = false, Version = notice?.Version ?? new EntryNoticeModel().Version };

            var body = new LocalizedText();
            foreach (var (language, value) in notice.Body ?? new LocalizedText())
            {
                if (IsValidBody(value)) body[language] = value;
            }

            return new EntryNoticeModel
            {
                Enabled = true,
                Title = notice.Title ?? new LocalizedText(),
                Body = body,
                AcknowledgeLabel = notice.AcknowledgeLabel ?? new LocalizedText(),
                DeclineLabel = notice.DeclineLabel,
                DeclineRedirectUrl = IsValidRedirectUrl(notice.DeclineRedirectUrl) ? notice.DeclineRedirectUrl : null,
                Version = notice.Version
            };
        }
    }
}
