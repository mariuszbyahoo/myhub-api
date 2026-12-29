using MyHub.VideoHosting.DTOs.Announcements;
using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DAL.Seed
{
    /// <summary>
    /// One parsed <c>.changes/*.md</c> release-note file: YAML-style front matter between <c>---</c>
    /// fences, then the markdown body.
    ///
    /// <code>
    /// ---
    /// slug: 2026-08-cooling-off
    /// kind: Release
    /// audience: AdminOnly
    /// severity: Info
    /// expiresAfterDays: 14
    /// title: Cooling-off, BYO OpenAI key, faster API
    /// ---
    ///
    /// markdown body
    /// </code>
    ///
    /// <para>
    /// Hand-rolled rather than a YAML package: the grammar is six flat scalar keys, and the alternative is
    /// a new NuGet dependency in the DAL — on a deploy-per-customer product where the migration path
    /// auto-applies at container start — for a parser we would use in exactly one place. If the front
    /// matter ever needs lists or nesting, that trade flips.
    /// </para>
    /// <para>
    /// Every parse failure is a MESSAGE, never an exception: a cosmetic content file must not be able to
    /// stop an instance booting (see <see cref="AnnouncementSeeder"/>).
    /// </para>
    /// </summary>
    public sealed class ChangesFile
    {
        /// <summary>The front-matter fence, opening and closing.</summary>
        private const string Fence = "---";

        /// <summary>Required. The seeder's idempotency key.</summary>
        public string Slug { get; private set; } = string.Empty;

        /// <summary>Required — a nameless announcement is not publishable.</summary>
        public string Title { get; private set; } = string.Empty;

        /// <summary>The markdown after the closing fence. May be empty (a title-only notice is legal).</summary>
        public string BodyMarkdown { get; private set; } = string.Empty;

        public AnnouncementKind Kind { get; private set; } = AnnouncementKind.Release;

        /// <summary>Defaults to AdminOnly — the narrowest audience wins when the key is absent.</summary>
        public AnnouncementAudience Audience { get; private set; } = AnnouncementAudience.AdminOnly;

        public AnnouncementSeverity Severity { get; private set; } = AnnouncementSeverity.Info;

        /// <summary>
        /// Days from the seeding moment until the announcement expires. NULL (key absent) = never expires.
        /// Relative rather than an absolute date on purpose: the same file seeds a fresh instance months
        /// after it was written, and a hardcoded date would arrive already expired.
        /// </summary>
        public int? ExpiresAfterDays { get; private set; }

        /// <summary>
        /// Parse <paramref name="content"/>. Returns FALSE with a human-readable
        /// <paramref name="error"/> — suitable for a log line an operator has to act on — for missing
        /// fences, a missing slug or title, and any value that does not parse as its type. An UNKNOWN key
        /// is ignored rather than rejected, so a file written against a later version of this format still
        /// seeds instead of silently vanishing from an older instance.
        /// </summary>
        public static bool TryParse(string? content, out ChangesFile? file, out string? error)
        {
            file = null;
            error = null;

            if (string.IsNullOrWhiteSpace(content))
            {
                error = "the file is empty";
                return false;
            }

            var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

            var i = 0;
            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
            if (i >= lines.Length || lines[i].Trim() != Fence)
            {
                error = $"expected a '{Fence}' front-matter fence on the first non-blank line";
                return false;
            }
            i++;

            var parsed = new ChangesFile();
            var closed = false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Trim() == Fence)
                {
                    closed = true;
                    i++;
                    break;
                }
                if (string.IsNullOrWhiteSpace(line)) continue;

                var separator = line.IndexOf(':');
                if (separator <= 0)
                {
                    error = $"front-matter line {i + 1} is not 'key: value' ('{Truncate(line)}')";
                    return false;
                }

                var key = line.Substring(0, separator).Trim();
                // Split on the FIRST colon only — a title legitimately contains colons.
                var value = Unquote(line.Substring(separator + 1).Trim());

                if (!seen.Add(key))
                {
                    error = $"front-matter key '{key}' appears twice";
                    return false;
                }

                switch (key.ToLowerInvariant())
                {
                    case "slug":
                        parsed.Slug = value;
                        break;
                    case "title":
                        parsed.Title = value;
                        break;
                    case "kind":
                        if (!Enum.TryParse<AnnouncementKind>(value, ignoreCase: true, out var kind))
                        {
                            error = $"'{value}' is not a valid kind";
                            return false;
                        }
                        parsed.Kind = kind;
                        break;
                    case "audience":
                        if (!Enum.TryParse<AnnouncementAudience>(value, ignoreCase: true, out var audience))
                        {
                            error = $"'{value}' is not a valid audience";
                            return false;
                        }
                        parsed.Audience = audience;
                        break;
                    case "severity":
                        if (!Enum.TryParse<AnnouncementSeverity>(value, ignoreCase: true, out var severity))
                        {
                            error = $"'{value}' is not a valid severity";
                            return false;
                        }
                        parsed.Severity = severity;
                        break;
                    case "expiresafterdays":
                        if (!int.TryParse(value, out var days) || days <= 0)
                        {
                            error = $"expiresAfterDays must be a positive whole number of days, got '{value}'";
                            return false;
                        }
                        parsed.ExpiresAfterDays = days;
                        break;
                    default:
                        // Forward compatible: an unrecognised key is not an error.
                        break;
                }
            }

            if (!closed)
            {
                error = $"the front matter is never closed with '{Fence}'";
                return false;
            }
            if (string.IsNullOrWhiteSpace(parsed.Slug))
            {
                error = "'slug' is required (it is the seeding idempotency key)";
                return false;
            }
            if (string.IsNullOrWhiteSpace(parsed.Title))
            {
                error = "'title' is required";
                return false;
            }

            // Leading blank lines between the fence and the prose are formatting, not content.
            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
            parsed.BodyMarkdown = string.Join("\n", lines, i, lines.Length - i).TrimEnd();

            file = parsed;
            return true;
        }

        /// <summary>Strip one matching pair of surrounding quotes, so a quoted title is accepted too.</summary>
        private static string Unquote(string value)
        {
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                return value.Substring(1, value.Length - 2);
            return value;
        }

        /// <summary>Keep an error log line readable when the offending line is long.</summary>
        private static string Truncate(string value)
            => value.Length <= 60 ? value.Trim() : value.Trim().Substring(0, 60) + "…";
    }
}
