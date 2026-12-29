using MyHub.VideoHosting.Contracts.Payments;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyHub.VideoHosting.Infrastructure.Payments
{
    /// <summary>
    /// Routes to the active <see cref="IPaymentProvider"/> by <see cref="PaymentMode"/>. All
    /// registered providers are injected and keyed on their Mode, so attaching a new payment
    /// operator per-deploy requires only one DI registration — mirroring VideoStorageProviderResolver.
    /// </summary>
    public class PaymentProviderResolver : IPaymentProviderResolver
    {
        private readonly IReadOnlyDictionary<PaymentMode, IPaymentProvider> _providers;

        public PaymentProviderResolver(IEnumerable<IPaymentProvider> providers)
        {
            _providers = providers.ToDictionary(p => p.Mode);
        }

        public IPaymentProvider Resolve(PaymentMode mode)
        {
            if (_providers.TryGetValue(mode, out var provider)) return provider;
            throw new NotSupportedException($"No payment provider is registered for mode '{mode}'.");
        }
    }
}
