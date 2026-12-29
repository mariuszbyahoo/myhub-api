using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Stripe;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // VerifyAndParseWebhook is the offline (crypto-only, no HTTP) projection of a verified Stripe event
    // into the vendor-neutral PaymentWebhookEvent. These construct genuinely-signed events (real HMAC
    // over the raw body with the test signing secret) so EventUtility.ConstructEvent accepts them, then
    // assert the mapping for every branch: products, account, renewal, ignored dahlia duplicates,
    // checkout, refund, unknown, and a tampered signature.
    public class PaymentWebhookParsingTests
    {
        private const string Secret = "whsec_test_signing_key";

        private static StripePaymentProviderBase Provider()
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ClientUrl"] = "https://spa.test" }).Build();
            return new StripeStandalonePaymentProvider(
                new StripeSecretKeyWrapper("sk_test_x"),
                new StripeWebhookSigningKeyWrapper(Secret),
                new ApplicationFeeWrapper(0.1m),
                new FakeProducts(),
                config,
                NullLogger<StripeStandalonePaymentProvider>.Instance);
        }

        // Wraps a data.object in a full Event envelope (matching the SDK's pinned api_version so the
        // 3-arg ConstructEvent's version check passes) and returns the (rawBody, signatureHeader) pair.
        private static (string body, string sig) SignedEvent(string type, string dataObjectJson, string? account = null)
        {
            var acc = account == null ? "" : $"\"account\":\"{account}\",";
            var body =
                $"{{\"id\":\"evt_test\",\"object\":\"event\",\"api_version\":\"{StripeConfiguration.ApiVersion}\"," +
                $"{acc}\"type\":\"{type}\",\"data\":{{\"object\":{dataObjectJson}}}}}";

            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ts}.{body}"));
            var hex = Convert.ToHexString(hash).ToLowerInvariant();
            return (body, $"t={ts},v1={hex}");
        }

        private static PaymentWebhookEvent Parse(string type, string dataObjectJson, string? account = null)
        {
            var (body, sig) = SignedEvent(type, dataObjectJson, account);
            return Provider().VerifyAndParseWebhook(body, sig);
        }

        [Theory]
        [InlineData("product.created")]
        [InlineData("product.updated")]
        public void Product_created_or_updated_maps_to_ProductUpserted(string type)
        {
            var evt = Parse(type, "{\"id\":\"prod_1\",\"object\":\"product\",\"name\":\"Plan\",\"description\":\"Desc\"}");
            Assert.Equal(PaymentEventType.ProductUpserted, evt.Type);
            Assert.Equal("prod_1", evt.ProductId);
            Assert.Equal("Plan", evt.ProductName);
            Assert.Equal("Desc", evt.ProductDescription);
        }

        [Fact]
        public void The_verified_event_id_is_surfaced_as_the_idempotency_key()
        {
            // KAN-103: the consumer dedupes on this, so it must come from the signed envelope.
            var evt = Parse("product.deleted", "{\"id\":\"prod_9\",\"object\":\"product\"}");
            Assert.Equal("evt_test", evt.EventId);
        }

        [Fact]
        public void Product_deleted_maps_to_ProductDeleted()
        {
            var evt = Parse("product.deleted", "{\"id\":\"prod_9\",\"object\":\"product\"}");
            Assert.Equal(PaymentEventType.ProductDeleted, evt.Type);
            Assert.Equal("prod_9", evt.ProductId);
        }

        [Fact]
        public void Account_updated_maps_to_ConnectAccountUpdated()
        {
            var evt = Parse("account.updated", "{\"id\":\"acct_1\",\"object\":\"account\"}", account: "acct_1");
            Assert.Equal(PaymentEventType.ConnectAccountUpdated, evt.Type);
            Assert.Equal("acct_1", evt.AccountId);
            Assert.Equal("acct_1", evt.ProductId);
        }

        [Fact]
        public void Invoice_payment_succeeded_maps_to_SubscriptionRenewed_with_period_and_subscription()
        {
            var data =
                "{\"id\":\"in_1\",\"object\":\"invoice\",\"customer\":\"cus_1\",\"currency\":\"pln\",\"amount_paid\":2460," +
                "\"lines\":{\"object\":\"list\",\"data\":[{\"id\":\"il_1\",\"object\":\"line_item\"," +
                "\"subscription\":\"sub_1\",\"period\":{\"start\":1710000000,\"end\":1712592000}}]}}";
            var evt = Parse("invoice.payment_succeeded", data);

            Assert.Equal(PaymentEventType.SubscriptionRenewed, evt.Type);
            Assert.Equal("cus_1", evt.CustomerId);
            Assert.Equal("pln", evt.Currency);
            Assert.Equal(2460, evt.AmountPaid);
            Assert.Equal("sub_1", evt.SubscriptionId);
            Assert.NotNull(evt.PeriodStart);
            Assert.NotNull(evt.PeriodEnd);
        }

        [Fact]
        public void A_renewal_invoice_carries_its_subscriptions_metadata()
        {
            var evt = Parse("invoice.payment_succeeded",
                "{\"id\":\"in_1\",\"object\":\"invoice\",\"customer\":\"cus_1\",\"parent\":{\"type\":\"subscription_details\"," +
                "\"subscription_details\":{\"subscription\":\"sub_1\",\"metadata\":{\"myhub_language\":\"pl\"}}}}");

            Assert.Equal("sub_1", evt.SubscriptionId);
            Assert.Equal("pl", evt.Metadata[InvoiceLanguage.MetadataKey]);
        }

        [Theory]
        [InlineData("invoice_payment.paid", "{\"id\":\"inp_1\",\"object\":\"invoice_payment\"}")]
        [InlineData("invoice.paid", "{\"id\":\"in_2\",\"object\":\"invoice\"}")]
        public void Dahlia_duplicate_paid_events_are_Ignored(string type, string data)
        {
            Assert.Equal(PaymentEventType.Ignored, Parse(type, data).Type);
        }

        [Fact]
        public void Checkout_session_completed_subscription_maps_to_CheckoutCompleted()
        {
            var data =
                "{\"id\":\"cs_1\",\"object\":\"checkout.session\",\"mode\":\"subscription\"," +
                "\"customer\":\"cus_1\",\"currency\":\"pln\",\"amount_total\":2460,\"payment_intent\":\"pi_1\"}";
            var evt = Parse("checkout.session.completed", data);

            Assert.Equal(PaymentEventType.CheckoutCompleted, evt.Type);
            Assert.Equal("subscription", evt.SessionMode);
            Assert.Equal("cus_1", evt.CustomerId);
            Assert.Equal("pln", evt.Currency);
            Assert.Equal(2460, evt.AmountTotal);
            Assert.Equal("pi_1", evt.PaymentReference);
            Assert.Null(evt.LineItemPriceId); // subscription mode: no line-item fetch
        }

        [Fact]
        public void Charge_refunded_maps_to_PaymentRefunded()
        {
            var evt = Parse("charge.refunded", "{\"id\":\"ch_1\",\"object\":\"charge\",\"customer\":\"cus_1\"}");
            Assert.Equal(PaymentEventType.PaymentRefunded, evt.Type);
            Assert.Equal("cus_1", evt.CustomerId);
        }

        [Fact]
        public void A_full_refund_carries_the_payment_intent_the_amounts_and_the_refunded_flag()
        {
            var evt = Parse("charge.refunded",
                "{\"id\":\"ch_1\",\"object\":\"charge\",\"customer\":\"cus_1\",\"payment_intent\":\"pi_1\",\"amount\":4900,\"amount_refunded\":4900,\"refunded\":true}");
            Assert.Equal("pi_1", evt.PaymentReference);
            Assert.Equal(4900, evt.AmountTotal);
            Assert.Equal(4900, evt.AmountRefunded);
            Assert.True(evt.Refunded);
        }

        [Fact]
        public void A_partial_refund_carries_refunded_false_and_the_part_refunded()
        {
            var evt = Parse("charge.refunded",
                "{\"id\":\"ch_1\",\"object\":\"charge\",\"customer\":\"cus_1\",\"payment_intent\":\"pi_1\",\"amount\":4900,\"amount_refunded\":1000,\"refunded\":false}");
            Assert.Equal("pi_1", evt.PaymentReference);
            Assert.Equal(4900, evt.AmountTotal);
            Assert.Equal(1000, evt.AmountRefunded);
            Assert.False(evt.Refunded);
        }

        [Fact]
        public void A_refunded_charge_without_a_payment_intent_carries_no_payment_reference()
        {
            var evt = Parse("charge.refunded",
                "{\"id\":\"ch_1\",\"object\":\"charge\",\"customer\":\"cus_1\",\"payment_intent\":null,\"amount\":4900,\"amount_refunded\":4900,\"refunded\":true}");
            Assert.Equal(PaymentEventType.PaymentRefunded, evt.Type);
            Assert.Null(evt.PaymentReference);
            Assert.True(evt.Refunded);
        }

        [Fact]
        public void Unrecognised_event_maps_to_Unknown()
        {
            var evt = Parse("customer.created", "{\"id\":\"cus_1\",\"object\":\"customer\"}");
            Assert.Equal(PaymentEventType.Unknown, evt.Type);
            Assert.Equal("customer.created", evt.RawType);
        }

        [Fact]
        public void A_tampered_signature_is_rejected()
        {
            var (body, _) = SignedEvent("product.created", "{\"id\":\"prod_1\",\"object\":\"product\"}");
            Assert.ThrowsAny<StripeException>(() =>
                Provider().VerifyAndParseWebhook(body, "t=1,v1=deadbeef"));
        }

        private sealed class FakeProducts : IStripeProductsService
        {
            public Task<SubscriptionPlanDto> UpsertStripeProduct(string productName, string productDescription) => throw new NotImplementedException();
            public Task<PriceDto> TogglePriceState(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
            public Task<IList<PriceDto>> GetStripePrices(string productId) => throw new NotImplementedException();
            public Task<PriceDto> GetPriceById(string priceId) => throw new NotImplementedException();
            public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, MyHub.VideoHosting.Contracts.Enums.ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, MyHub.VideoHosting.Contracts.Enums.ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
        }
    }
}
