using System;

namespace MyHub.VideoHosting.DTOs.Comments
{
    /// <summary>
    /// A comment as returned to the client. The comment LIST is public (anonymous readers), so this
    /// record is a PUBLIC surface: it must never carry PII.
    ///
    /// <para><b>Author</b> is a non-PII display label, not the stored identity. Identity's UserName is
    /// the email in sfw-mvp, so <see cref="ToDisplayLabel"/> reduces it to the local part before "@"
    /// before it ever leaves the server. The raw UserName and the UserId are deliberately NOT on this
    /// record — anonymous callers must not be able to harvest addresses or correlate user ids.</para>
    ///
    /// <para><b>IsMine</b> is computed server-side per request (author == caller). It is a UI hint only:
    /// DELETE is enforced independently in the repository against the stored UserId, so a forged
    /// IsMine grants nothing.</para>
    ///
    /// TODO(UserName): when the dedicated UserName feature lands, feed it into Author directly and the
    /// local-part reduction becomes unnecessary.
    /// </summary>
    public record CommentDto(
        Guid Id,
        string Author,
        Guid VideoMetadataId,
        string Content,
        DateTimeOffset CreatedAt,
        bool IsMine)
    {
        /// <summary>
        /// Reduces a stored Identity UserName to a publishable label: the local part before "@" when it
        /// looks like an email, otherwise the name as-is. Falls back to "User" when empty, so the
        /// response never contains an empty author. THE single place this reduction happens.
        /// </summary>
        /// <summary>
        /// THE author-label rule: a user's chosen DisplayName when they have set one, otherwise the
        /// email-local-part fallback. Every projection that returns an author goes through here, so the
        /// public list and the admin moderation queue can never disagree — or leak an address.
        /// </summary>
        public static string ResolveAuthor(string? displayName, string? userName)
            => !string.IsNullOrWhiteSpace(displayName) ? displayName.Trim() : ToDisplayLabel(userName);

        public static string ToDisplayLabel(string? userName)
        {
            if (string.IsNullOrWhiteSpace(userName)) return "User";

            var at = userName.IndexOf('@');
            if (at < 0) return userName;
            if (at == 0) return "User"; // pathological "@example.com" — no local part to show

            return userName.Substring(0, at);
        }
    }
}
