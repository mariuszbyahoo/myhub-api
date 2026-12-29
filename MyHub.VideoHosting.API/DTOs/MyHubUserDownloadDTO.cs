namespace MyHub.VideoHosting.API.DTOs
{
    public class MyHubUserDownloadDTO
    {
        public string UserEmail { get; set; }
        public string Role { get; set; }
        public string IsUserActive { get; set; }
        /// <summary>ISO 8601 UTC (<c>...Z</c>); null = never subscribed.</summary>
        public string? InvoicePeriodStartDateUTC { get; set; }
        /// <summary>ISO 8601 UTC (<c>...Z</c>); null = never subscribed.</summary>
        public string? InvoicePeriodEndDateUTC { get; set; }
        public string StripeCustomerId { get; set; }
        /// <summary>ISO 8601 UTC (<c>...Z</c>); null = unknown.</summary>
        public string? CreatedAtUtc { get; set; }
        /// <summary>ISO 8601 UTC (<c>...Z</c>); null = unconfirmed or unknown.</summary>
        public string? EmailConfirmedAtUtc { get; set; }
        /// <summary>ISO 8601 UTC (<c>...Z</c>); null = none recorded.</summary>
        public string? LastSignInAtUtc { get; set; }
        /// <summary>Invoice address; each field is "" for a user without an address.</summary>
        public string FirstName { get; set; } = "";
        public string LastName { get; set; } = "";
        public string Street { get; set; } = "";
        public string HouseNo { get; set; } = "";
        public string AppartmentNo { get; set; } = "";
        public string PostCode { get; set; } = "";
        public string City { get; set; } = "";
        public string Country { get; set; } = "";

        public MyHubUserDownloadDTO(string userEmail, string role, string isUserActive, string? invoicePeriodStartDateUTC, string? invoicePeriodEndDateUTC, string stripeCustomerId)
        {
            UserEmail = userEmail;
            Role = role;
            IsUserActive = isUserActive;
            InvoicePeriodStartDateUTC = invoicePeriodStartDateUTC;
            InvoicePeriodEndDateUTC = invoicePeriodEndDateUTC;
            StripeCustomerId = stripeCustomerId;
        }
    }
}
