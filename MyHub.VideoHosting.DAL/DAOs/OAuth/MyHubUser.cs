using Microsoft.AspNetCore.Identity;
using System.Runtime.CompilerServices;

namespace MyHub.VideoHosting.DAL.DAOs.OAuth
{
    public class MyHubUser : IdentityUser
    {
        public string StripeCustomerId { get; set; }
        public DateTime SubscriptionStartDateUTC { get; set; }
        public DateTime SubscriptionEndDateUTC { get; set; }
        /// <summary>
        /// Id of Hangfire Job, which will create a subscription in the background after 14 days cooling off period
        /// </summary>
        public string? HangfireJobId { get; set; }
        /// <summary>
        /// Optional public display name, shown as the author on comments. NULL (the default, and the
        /// value for every pre-existing user) falls back to the email local part — never the raw email.
        /// Deliberately a plain profile column read from the DB at projection time: it is NOT a claim and
        /// NOT part of token issuance, so adding it required no change to JWT/IdP identity.
        /// </summary>
        public string? DisplayName { get; set; }
        public Address? Address { get; set; }
        /// <summary>When the account was created (UTC). Set once by <c>AppDbContext</c> when the row is added; NULL = unknown (older accounts).</summary>
        [PersonalData]
        public DateTime? CreatedAtUtc { get; set; }
        /// <summary>When the e-mail was confirmed for the first time (UTC). Set by <c>AppDbContext</c>, never overwritten; NULL = unconfirmed or unknown.</summary>
        [PersonalData]
        public DateTime? EmailConfirmedAtUtc { get; set; }
        /// <summary>The last successful interactive sign-in (UTC), written by <c>AccountSignInService</c>; NULL = none recorded.</summary>
        [PersonalData]
        public DateTime? LastSignInAtUtc { get; set; }
    }
}
