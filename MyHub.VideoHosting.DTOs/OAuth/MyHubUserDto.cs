
namespace MyHub.VideoHosting.DTOs.OAuth
{
    public class MyHubUserDto
    {
        public Guid Id { get; set; }
        public string UserEmail { get; set; }
        public string Role { get; set; }
        public bool IsActive { get; set; }
        public string StripeCustomerId { get; set; }
        public DateTime SubscriptionStartDateUTC { get; set; }
        public DateTime SubscriptionEndDateUTC { get; set; }
        /// <summary>
        /// Id of Hangfire Job, which will create a subscription in the background after 14 days cooling off period
        /// </summary>
        public string? HangfireJobId { get; set; }
        public InvoiceAddressDto? Address { get; set; }
        /// <summary>Account creation (UTC); null = unknown.</summary>
        public DateTime? CreatedAtUtc { get; set; }
        /// <summary>First e-mail confirmation (UTC); null = unconfirmed or unknown.</summary>
        public DateTime? EmailConfirmedAtUtc { get; set; }
        /// <summary>Last successful interactive sign-in (UTC); null = none recorded.</summary>
        public DateTime? LastSignInAtUtc { get; set; }
        public MyHubUserDto(Guid id, string userEmail, string role, bool isActive, string stripeCustomerId, DateTime subscriptionStartDateUTC, DateTime subscriptionEndDateUTC, string? hangfireJobId)
        {
            Id = id;
            UserEmail = userEmail;
            Role = role;
            IsActive = isActive;
            StripeCustomerId = stripeCustomerId;
            SubscriptionStartDateUTC = subscriptionStartDateUTC;
            SubscriptionEndDateUTC = subscriptionEndDateUTC;
            HangfireJobId = hangfireJobId;
        }

        public MyHubUserDto(Guid id, string userEmail, string role, bool isActive, string stripeCustomerId, DateTime subscriptionStartDateUTC, DateTime subscriptionEndDateUTC, string? hangfireJobId, InvoiceAddressDto? address)
        {
            Id = id;
            UserEmail = userEmail;
            Role = role;
            IsActive = isActive;
            StripeCustomerId = stripeCustomerId;
            SubscriptionStartDateUTC = subscriptionStartDateUTC;
            SubscriptionEndDateUTC = subscriptionEndDateUTC;
            HangfireJobId = hangfireJobId;
            Address = address;
        }
    }
}
