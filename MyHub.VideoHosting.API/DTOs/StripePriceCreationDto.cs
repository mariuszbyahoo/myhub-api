using MyHub.VideoHosting.Contracts.Enums;
using System;

namespace MyHub.VideoHosting.API.DTOs
{
    public class StripePriceCreationDto
    {
        public string StripeProductId { get; set; }
        public string CurrencyCode { get; set; }
        public int UnitAmount { get; set; }

        /// <summary>
        /// When true, create a ONE-TIME (non-recurring) price for lifetime content access and record
        /// a ContentPrice mapping to <see cref="TargetType"/>/<see cref="TargetId"/> instead of the
        /// default monthly recurring price. ⚠ BILLING-REVIEW.
        /// </summary>
        public bool OneTime { get; set; }
        public ContentTargetType TargetType { get; set; }
        public Guid TargetId { get; set; }
    }
}
