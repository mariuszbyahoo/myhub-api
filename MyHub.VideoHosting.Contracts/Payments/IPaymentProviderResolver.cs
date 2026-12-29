namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// Selects the payment provider by <see cref="PaymentMode"/> (mirrors the storage/playback
    /// resolvers). One mode is active per deploy; adding a vendor is one DI registration.
    /// </summary>
    public interface IPaymentProviderResolver
    {
        IPaymentProvider Resolve(PaymentMode mode);
    }
}
