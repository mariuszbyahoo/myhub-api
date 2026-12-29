using System;
using System.Linq;
using MyHub.VideoHosting.Services.IdP;
using Xunit;

namespace MyHub.VideoHosting.Tests.IdP
{
    // A temporary inbox confirms the activation email exactly like a real one, so a disposable-domain
    // account is indistinguishable from a legitimate user once it exists. These pin the matching rules the
    // registration page depends on: how a domain is pulled out of an address, the subdomain policy, and the
    // fact that the vendored list is on disk in the build output rather than fetched from github.com.
    public class DisposableEmailDomainBlocklistTests
    {
        private static DisposableEmailDomainBlocklist Small() =>
            DisposableEmailDomainBlocklist.FromDomains(new[] { "mailinator.com", "niepodam.pl", "10minutemail.com" });

        #region normal path

        [Theory]
        [InlineData("user@mailinator.com")]
        [InlineData("user@niepodam.pl")]
        [InlineData("someone.else+tag@10minutemail.com")]
        public void A_known_disposable_domain_is_rejected(string email)
        {
            Assert.True(Small().IsDisposable(email));
        }

        [Theory]
        [InlineData("user@gmail.com")]
        [InlineData("ceo@some-business.co.uk")]
        [InlineData("kontakt@example.com")]
        public void A_normal_domain_is_accepted(string email)
        {
            Assert.False(Small().IsDisposable(email));
        }

        [Fact]
        public void Lookup_does_not_depend_on_the_list_being_lowercase_already()
        {
            // Entries are normalised on load, so a sloppily-edited local supplement still matches.
            var blocklist = DisposableEmailDomainBlocklist.FromDomains(new[] { "  MAILINATOR.COM  ", "", "   ", "# a comment" });

            Assert.True(blocklist.IsDisposable("user@mailinator.com"));
            Assert.Equal(1, blocklist.Count);
        }

        #endregion

        #region edge cases

        [Theory]
        [InlineData("user@MAILINATOR.COM")]
        [InlineData("user@Mailinator.Com")]
        [InlineData("USER@MAILINATOR.COM")]
        [InlineData("  user@mailinator.com  ")]
        [InlineData("user@ mailinator.com ")]
        public void Case_and_whitespace_variants_of_a_blocked_domain_are_rejected(string email)
        {
            Assert.True(Small().IsDisposable(email));
        }

        [Theory]
        [InlineData("user@mailinator.com.")]
        [InlineData("user@MAILINATOR.COM.")]
        [InlineData("user@mailinator.com..")]
        public void A_trailing_dot_domain_is_rejected(string email)
        {
            // A fully-qualified name ends in the empty root label; without the trim it would slip past.
            Assert.True(Small().IsDisposable(email));
        }

        [Theory]
        [InlineData("user@foo.mailinator.com")]
        [InlineData("user@a.b.mailinator.com")]
        [InlineData("user@Foo.Mailinator.Com.")]
        public void Subdomains_of_a_blocked_domain_are_rejected(string email)
        {
            // SUBDOMAIN POLICY (KAN-90): the domain and every parent up to - but excluding - the bare TLD
            // are probed. Upstream lists registrable domains, so exact-match-only would let these through.
            Assert.True(Small().IsDisposable(email));
        }

        [Fact]
        public void A_single_label_entry_can_never_blocklist_an_entire_tld()
        {
            // The walk stops before the bare TLD, so even a bad entry slipping into the file cannot take
            // out every .com address.
            var blocklist = DisposableEmailDomainBlocklist.FromDomains(new[] { "com" });

            Assert.False(blocklist.IsDisposable("user@gmail.com"));
            Assert.False(blocklist.IsDisposable("user@mailinator.com"));
        }

        [Fact]
        public void A_blocked_domain_does_not_block_a_domain_that_merely_ends_with_its_text()
        {
            // Label-wise walking, not a suffix string match: notmailinator.com is a different domain.
            Assert.False(Small().IsDisposable("user@notmailinator.com"));
            Assert.False(Small().IsDisposable("user@mailinator.com.evil.example"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not-an-email")]
        [InlineData("user@")]
        [InlineData("user@.")]
        [InlineData("@mailinator.com")] // no local part: still a disposable domain
        public void Malformed_input_never_throws(string? email)
        {
            var exception = Record.Exception(() => Small().IsDisposable(email));

            Assert.Null(exception);
        }

        [Fact]
        public void An_address_with_no_domain_part_is_left_to_the_EmailAddress_attribute()
        {
            // Shape validation is not this type's job - it only answers "is this domain disposable".
            Assert.Null(DisposableEmailDomainBlocklist.DomainOf("not-an-email"));
            Assert.Null(DisposableEmailDomainBlocklist.DomainOf("user@"));
            Assert.False(Small().IsDisposable("not-an-email"));
        }

        [Fact]
        public void The_domain_is_taken_after_the_LAST_at_sign()
        {
            Assert.Equal("mailinator.com", DisposableEmailDomainBlocklist.DomainOf("\"weird@local\"@Mailinator.COM"));
            Assert.True(Small().IsDisposable("\"weird@local\"@mailinator.com"));
        }

        [Fact]
        public void FromDomains_rejects_a_null_sequence()
        {
            Assert.Throws<ArgumentNullException>(() => DisposableEmailDomainBlocklist.FromDomains(null!));
        }

        #endregion

        #region the vendored asset

        [Fact]
        public void The_blocklist_loads_from_the_vendored_asset_with_no_network_call()
        {
            // LoadEmbedded() reads two manifest resources out of the already-loaded assembly. There is no
            // HttpClient anywhere in the type - a github.com outage cannot affect startup. Non-empty is the
            // assertion that matters: an empty set would silently accept every disposable domain forever.
            var blocklist = DisposableEmailDomainBlocklist.LoadEmbedded();

            Assert.True(blocklist.Count > 1000, $"expected the upstream snapshot, got {blocklist.Count} domains");
        }

        [Theory]
        [InlineData("user@mailinator.com")]  // upstream list
        [InlineData("user@niepodam.pl")]     // local supplement - upstream does not carry it
        [InlineData("user@10minutemail.com")]
        [InlineData("user@guerrillamail.com")]
        [InlineData("user@yopmail.com")]
        [InlineData("user@MAILINATOR.COM.")]
        [InlineData("user@inbox.mailinator.com")]
        public void The_vendored_list_blocks_the_providers_named_in_the_ticket(string email)
        {
            Assert.True(DisposableEmailDomainBlocklist.LoadEmbedded().IsDisposable(email));
        }

        [Theory]
        [InlineData("user@gmail.com")]
        [InlineData("user@outlook.com")]
        [InlineData("user@example.com")]
        [InlineData("user@wp.pl")]
        public void The_vendored_list_leaves_ordinary_providers_alone(string email)
        {
            Assert.False(DisposableEmailDomainBlocklist.LoadEmbedded().IsDisposable(email));
        }

        [Fact]
        public void Both_embedded_resources_are_present_in_the_built_assembly()
        {
            // Guards the EmbeddedResource/LogicalName items in the csproj: rename a file without updating
            // them and LoadEmbedded() throws at startup rather than here.
            var names = typeof(DisposableEmailDomainBlocklist).Assembly.GetManifestResourceNames();

            Assert.Contains(DisposableEmailDomainBlocklist.UpstreamResourceName, names);
            Assert.Contains(DisposableEmailDomainBlocklist.LocalResourceName, names);
        }

        [Fact]
        public void Comment_and_blank_lines_in_the_vendored_files_are_not_loaded_as_domains()
        {
            // Both files carry a provenance header. Recount the resources independently: if the loader ever
            // started swallowing '#' lines as domains, the loaded count would exceed the real entry count.
            var assembly = typeof(DisposableEmailDomainBlocklist).Assembly;
            var expected = new[] { DisposableEmailDomainBlocklist.UpstreamResourceName, DisposableEmailDomainBlocklist.LocalResourceName }
                .SelectMany(name =>
                {
                    using var stream = assembly.GetManifestResourceStream(name)!;
                    using var reader = new System.IO.StreamReader(stream);
                    return reader.ReadToEnd().Split('\n');
                })
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && line[0] != '#')
                .Select(line => line.TrimEnd('.').ToLowerInvariant())
                .Where(line => line.Length > 0)
                .Distinct()
                .Count();

            Assert.Equal(expected, DisposableEmailDomainBlocklist.LoadEmbedded().Count);
        }

        [Fact]
        public void The_rejection_contract_is_the_wording_the_acceptance_criteria_asked_for()
        {
            // Both strings are a contract: the message is user-visible copy, the code is what anything
            // branching on the refusal matches against.
            Assert.Equal("Please use a permanent email address", DisposableEmailDomainBlocklist.RejectionMessage);
            Assert.Equal("email-domain-disposable", DisposableEmailDomainBlocklist.RejectionCode);
        }

        #endregion

        #region test backfill: direct tests per function

        [Fact]
        public void LoadEmbedded_twice_gives_the_same_domain_count()
            => Assert.Equal(DisposableEmailDomainBlocklist.LoadEmbedded().Count, DisposableEmailDomainBlocklist.LoadEmbedded().Count);

        [Fact]
        public void FromDomains_builds_a_list_that_blocks_exactly_its_domains()
        {
            var blocklist = DisposableEmailDomainBlocklist.FromDomains(new[] { "trash.example", "spam.pl" });

            Assert.Equal(2, blocklist.Count);
            Assert.True(blocklist.IsDisposable("a@trash.example"));
            Assert.False(blocklist.IsDisposable("a@example.com"));
        }

        [Fact]
        public void FromDomains_counts_case_and_trailing_dot_duplicates_once()
            => Assert.Equal(1, DisposableEmailDomainBlocklist.FromDomains(new[] { "Trash.Example", "trash.example.", "TRASH.EXAMPLE" }).Count);

        [Fact]
        public void FromDomains_of_an_empty_sequence_blocks_nothing()
        {
            var blocklist = DisposableEmailDomainBlocklist.FromDomains(Array.Empty<string>());

            Assert.Equal(0, blocklist.Count);
            Assert.False(blocklist.IsDisposable("user@mailinator.com"));
        }

        [Fact]
        public void DomainOf_is_the_lower_cased_part_after_the_at_sign()
            => Assert.Equal("example.com", DisposableEmailDomainBlocklist.DomainOf("User@Example.COM"));

        [Theory]
        [InlineData("user@example.com.", "example.com")]
        [InlineData("  user@ example.com  ", "example.com")]
        public void DomainOf_drops_a_trailing_dot_and_surrounding_whitespace(string email, string expected)
            => Assert.Equal(expected, DisposableEmailDomainBlocklist.DomainOf(email));

        [Theory]
        [InlineData("user@.")]
        [InlineData("   ")]
        public void DomainOf_of_a_domain_that_is_only_a_dot_or_blank_is_null(string email)
            => Assert.Null(DisposableEmailDomainBlocklist.DomainOf(email));

        #endregion
    }
}
