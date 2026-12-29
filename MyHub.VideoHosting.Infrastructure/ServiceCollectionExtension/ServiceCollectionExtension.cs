using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Infrastructure.Payments;
using System.Globalization;
using PdfSharp.Fonts;
using Microsoft.Extensions.Configuration;

namespace MyHub.VideoHosting.Infrastructure.ServiceCollectionExtension
{
    public static class ServiceCollectionExtension
    {
        // Config sourcing only: the old Azure Key Vault is decommissioned, so the Stripe
        // secret key, webhook signing key, and platform application fee are now read from
        // IConfiguration (appsettings / user-secrets / env vars) using the SAME secret names
        // that Key Vault used. The wrapper registrations and downstream key usage are unchanged.
        public static IServiceCollection AddInfrastructureConfiguration(this IServiceCollection services, IConfiguration configuration)
        {
            // Per-deploy payment mode selects the active IPaymentProvider (Connect | Standalone | None).
            // Default None so a deploy boots content-only with zero payment configuration.
            if (!Enum.TryParse<PaymentMode>(configuration["PaymentMode"], ignoreCase: true, out var paymentMode))
                paymentMode = PaymentMode.None;

            string stripeSecretKey;
            string stripeWebhookSigningKey;
            if (Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") == "Production")
            {
                stripeSecretKey = configuration["StripeSecretAPIKey"];
                stripeWebhookSigningKey = configuration["StripeSecretWebhookSigningKey"];
            }
            else
            {
                stripeSecretKey = configuration["StripeTestAPIKey"];
                stripeWebhookSigningKey = configuration["StripeTestWebhookSigningKey"];
            }

            if (paymentMode == PaymentMode.None)
            {
                // Payments disabled: the NullPaymentProvider is active and makes no Stripe calls,
                // so missing keys are expected. Default them to empty/placeholder without throwing
                // so the deploy boots with no payment configuration at all.
                if (string.IsNullOrWhiteSpace(stripeSecretKey)) stripeSecretKey = string.Empty;
                if (string.IsNullOrWhiteSpace(stripeWebhookSigningKey)) stripeWebhookSigningKey = "whsec_PLACEHOLDER";
                Console.WriteLine("[startup] PaymentMode=None: payments are disabled; Stripe configuration is not required.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(stripeSecretKey))
                    throw new InvalidOperationException($"PaymentMode={paymentMode} requires a Stripe secret API key. Set 'StripeTestAPIKey' (or 'StripeSecretAPIKey' in Production) in configuration.");
                if (string.IsNullOrWhiteSpace(stripeWebhookSigningKey))
                {
                    // The webhook signing key is only exercised when webhooks are verified.
                    // Default to a placeholder so the app boots; real signature verification will
                    // fail loudly if ever attempted with this placeholder. Set
                    // 'StripeTestWebhookSigningKey' (or 'StripeSecretWebhookSigningKey' in Production).
                    stripeWebhookSigningKey = "whsec_PLACEHOLDER";
                    Console.WriteLine("[startup] WARNING: Stripe webhook signing key not configured; using placeholder. Set 'StripeTestWebhookSigningKey' before testing webhooks.");
                }
            }

            var nettApplicationFee = configuration["NettApplicationFee"];
            if (string.IsNullOrWhiteSpace(nettApplicationFee)) nettApplicationFee = "0.1";

            // Only Connect has a platform to pay. Anywhere else a leftover NettApplicationFee must have no effect.
            services.AddSingleton(w => new ApplicationFeeWrapper(
                paymentMode == PaymentMode.Connect ? decimal.Parse(nettApplicationFee, CultureInfo.InvariantCulture) : 0m));
            services.AddSingleton(w => new StripeSecretKeyWrapper(stripeSecretKey));
            services.AddSingleton(w => new StripeWebhookSigningKeyWrapper(stripeWebhookSigningKey));

            // Payment provider abstraction: all three providers are registered and the resolver
            // keys them by PaymentMode, so attaching a different payment operator per-deploy is one
            // registration (mirrors VideoStorageProviderResolver). The active provider (chosen by
            // the configured mode) is what consumers inject as IPaymentProvider. ⚠ BILLING-REVIEW.
            services.AddScoped<StripeConnectPaymentProvider>();
            services.AddScoped<StripeStandalonePaymentProvider>();
            services.AddScoped<NullPaymentProvider>();
            services.AddScoped<IPaymentProviderResolver>(sp => new PaymentProviderResolver(new IPaymentProvider[]
            {
                sp.GetRequiredService<StripeConnectPaymentProvider>(),
                sp.GetRequiredService<StripeStandalonePaymentProvider>(),
                sp.GetRequiredService<NullPaymentProvider>(),
            }));
            services.AddScoped<IPaymentProvider>(sp => sp.GetRequiredService<IPaymentProviderResolver>().Resolve(paymentMode));
            // (Azure Blob storage fully removed — video + posters live on Cloudflare R2.)
            GlobalFontSettings.FontResolver ??= new FileFontResolver();
            return services;
        }
    }
}
