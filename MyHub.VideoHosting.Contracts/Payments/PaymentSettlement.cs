namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>Vendor-neutral settled-payment info (amount + currency) used for invoice generation.</summary>
    public class PaymentSettlement
    {
        public long AmountReceived { get; set; }
        public string Currency { get; set; } = string.Empty;
    }
}
