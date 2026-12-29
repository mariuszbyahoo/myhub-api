using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.DTOs.Stripe;

namespace MyHub.VideoHosting.IntegrationTests
{
    // Controllable stand-in for Stripe. The only method the reconciliation guard calls is GetPriceById; its
    // reported IsActive is settable so a test can make Stripe "report a price inactive" without a live
    // account. Everything else is unused by these tests.
    public sealed class FakeStripeProductsService : IStripeProductsService
    {
        // Default: a price reports active. A test sets this false to simulate a Stripe-panel deactivation.
        public bool PriceIsActive { get; set; } = true;

        public Task<PriceDto> GetPriceById(string priceId) =>
            Task.FromResult(new PriceDto(priceId, PriceIsActive, "prod_fake", "pln", 1500, string.Empty));

        public Task<PriceDto> TogglePriceState(string priceId) =>
            Task.FromResult(new PriceDto(priceId, false, "prod_fake", "pln", 1500, string.Empty));
        public Task<PriceDto> ActivateStripePrice(string priceId) =>
            Task.FromResult(new PriceDto(priceId, true, "prod_fake", "pln", 1500, string.Empty));
        public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) =>
            Task.FromResult(new PriceDto("price_fake", true, productId, currencyCode, unitAmount, "month"));
        public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) =>
            Task.FromResult(new PriceDto("price_fake", true, productId, currencyCode, unitAmount, string.Empty));
        public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) =>
            Task.FromResult(new PriceDto("price_fake_" + Guid.NewGuid().ToString("N"), true, productId, currencyCode, unitAmount, string.Empty));
        public Task<SubscriptionPlanDto> UpsertStripeProduct(string productName, string productDescription) =>
            throw new NotImplementedException();
        public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
        public Task<IList<PriceDto>> GetStripePrices(string productId) => throw new NotImplementedException();
        public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
    }
}
