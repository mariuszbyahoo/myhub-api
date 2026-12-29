using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace MyHub.VideoHosting.Services.IdP
{
    /// <summary>
    /// The set of email domains belonging to disposable / temporary inbox providers (mailinator.com,
    /// niepodam.pl, ...), loaded once at startup and consulted on the registration path only.
    ///
    /// WHY: a temporary inbox confirms the activation email just like a real one, so such accounts pass
    /// every downstream check and are indistinguishable from legitimate users afterwards. Refusing them at
    /// the registration form is the only cheap place to act.
    ///
    /// NO NETWORK ON THE BOOT PATH: the upstream list is vendored into this assembly as an embedded
    /// resource (see Resources/disposable-email-domains.txt) rather than fetched at startup. The API
    /// already refuses to boot on a bad ADMIN_PASSWORD / JWT key; adding a github.com round-trip to that
    /// same path would turn a GitHub outage into a failed deploy on every customer instance. Refreshing
    /// the snapshot is a commit, not a runtime fetch.
    ///
    /// SCOPE: this type is a gate on NEW registrations. Nothing here reads, revalidates or migrates stored
    /// emails, and it is deliberately not wired into the login path - an account that already exists on a
    /// blocklisted domain keeps working.
    /// </summary>
    public sealed class DisposableEmailDomainBlocklist
    {
        /// <summary>Stable machine-readable code for the refusal, used in logs.</summary>
        public const string RejectionCode = "email-domain-disposable";

        /// <summary>The message shown to the person registering. Wording fixed by KAN-90's acceptance criteria.</summary>
        public const string RejectionMessage = "Please use a permanent email address";

        /// <summary>Manifest name of the vendored upstream snapshot.</summary>
        public const string UpstreamResourceName = "MyHub.VideoHosting.Services.Resources.disposable-email-domains.txt";

        /// <summary>Manifest name of the local supplement (domains upstream does not carry yet).</summary>
        public const string LocalResourceName = "MyHub.VideoHosting.Services.Resources.disposable-email-domains.local.txt";

        private readonly HashSet<string> _domains;

        private DisposableEmailDomainBlocklist(HashSet<string> domains) => _domains = domains;

        /// <summary>Number of distinct domains loaded. Exposed so startup can log it and tests can assert it is non-empty.</summary>
        public int Count => _domains.Count;

        /// <summary>
        /// Reads both embedded lists into one case-insensitive set. Call once at startup and register the
        /// result as a singleton - lookups are then O(labels-in-domain) hash probes per registration.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// A resource is missing from the assembly, or the merged result is empty. Both mean the build
        /// output is broken; failing loudly at boot beats silently accepting every disposable domain
        /// forever, which is a failure nobody would notice.
        /// </exception>
        public static DisposableEmailDomainBlocklist LoadEmbedded()
        {
            var assembly = typeof(DisposableEmailDomainBlocklist).GetTypeInfo().Assembly;
            var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var resourceName in new[] { UpstreamResourceName, LocalResourceName })
            {
                using var stream = assembly.GetManifestResourceStream(resourceName)
                    ?? throw new InvalidOperationException(
                        $"Embedded resource '{resourceName}' is missing from {assembly.GetName().Name}.dll. " +
                        "The disposable-email blocklist is a committed build asset - check the EmbeddedResource " +
                        "item in MyHub.VideoHosting.Services.csproj.");

                using var reader = new StreamReader(stream);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    var entry = NormaliseEntry(line);
                    if (entry != null) domains.Add(entry);
                }
            }

            if (domains.Count == 0)
            {
                throw new InvalidOperationException(
                    "The disposable-email blocklist loaded zero domains. The embedded resources exist but " +
                    "contain no usable entries - the vendored snapshot is empty or corrupt.");
            }

            return new DisposableEmailDomainBlocklist(domains);
        }

        /// <summary>Builds a blocklist from an explicit set of domains. For tests and for callers that vendor their own list.</summary>
        public static DisposableEmailDomainBlocklist FromDomains(IEnumerable<string> domains)
        {
            if (domains == null) throw new ArgumentNullException(nameof(domains));

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var domain in domains)
            {
                var entry = NormaliseEntry(domain);
                if (entry != null) set.Add(entry);
            }
            return new DisposableEmailDomainBlocklist(set);
        }

        /// <summary>
        /// The normalised domain of an email address: lowercased, trimmed, everything after the LAST '@',
        /// with any trailing dot (the root label in a fully-qualified name) removed. Returns <c>null</c>
        /// when there is no domain part to speak of - shape validation is <c>[EmailAddress]</c>'s job, not
        /// this type's.
        /// </summary>
        public static string? DomainOf(string? email)
        {
            if (string.IsNullOrWhiteSpace(email)) return null;

            var trimmed = email.Trim();
            var at = trimmed.LastIndexOf('@');
            if (at < 0 || at == trimmed.Length - 1) return null;

            var domain = trimmed.Substring(at + 1).Trim().TrimEnd('.').ToLowerInvariant();
            return domain.Length == 0 ? null : domain;
        }

        /// <summary>
        /// Whether the address belongs to a known disposable provider.
        ///
        /// SUBDOMAIN POLICY: the domain AND each of its parents are checked, stopping before the bare TLD.
        /// The upstream file lists registrable domains, so an exact match alone would let
        /// <c>foo.mailinator.com</c> straight through - and several providers hand out exactly that shape.
        /// <c>a.b.mailinator.com</c> therefore probes <c>a.b.mailinator.com</c>, <c>b.mailinator.com</c>,
        /// <c>mailinator.com</c> and stops; <c>com</c> is never probed, so a single-label entry could not
        /// blocklist an entire TLD even if one slipped into the file.
        /// </summary>
        public bool IsDisposable(string? email)
        {
            var domain = DomainOf(email);
            if (domain == null) return false;

            var candidate = domain;
            while (true)
            {
                if (_domains.Contains(candidate)) return true;

                var dot = candidate.IndexOf('.');
                if (dot < 0) return false;

                var parent = candidate.Substring(dot + 1);
                // Stop at the registrable level: a parent with no dot left is a bare TLD.
                if (parent.IndexOf('.') < 0) return false;

                candidate = parent;
            }
        }

        /// <summary>One line of a blocklist file, or <c>null</c> for blanks and '#' comments.</summary>
        private static string? NormaliseEntry(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;

            var entry = line.Trim();
            if (entry[0] == '#') return null;

            entry = entry.TrimEnd('.').ToLowerInvariant();
            return entry.Length == 0 ? null : entry;
        }
    }
}
