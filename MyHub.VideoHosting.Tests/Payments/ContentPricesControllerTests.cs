using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Stripe;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests.Payments
{
    // GET /ContentPrices/for: the active one-time price of a target, enriched from Stripe; "no price" is 200 null.
    public class ContentPricesControllerTests
    {
        private readonly Recorder<IContentPriceRepository> _prices = Recorder<IContentPriceRepository>.Create();
        private readonly Recorder<IStripeProductsService> _stripe = Recorder<IStripeProductsService>.Create();
        private ContentPricesController Controller() => new(_prices.Proxy, _stripe.Proxy);

        private static ContentPriceInfo Mapping(Guid target) => new()
        {
            Id = Guid.NewGuid(), StripePriceId = "price_1", TargetType = ContentTargetType.Video, TargetId = target, Active = true,
        };

        [Fact]
        public async Task GetForTarget_returns_the_mapping_enriched_with_the_stripe_amount()
        {
            var target = Guid.NewGuid();
            _prices.Returns[nameof(IContentPriceRepository.GetActiveForTarget)] = Task.FromResult<ContentPriceInfo?>(Mapping(target));
            _stripe.Returns[nameof(IStripeProductsService.GetPriceById)] = Task.FromResult(new PriceDto("price_1", true, "prod_1", "pln", 4900, null!));

            var result = await Controller().GetForTarget(ContentTargetType.Video, target);

            var info = Assert.IsType<ContentPriceInfo>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.Equal(target, info.TargetId);
            Assert.Equal(4900, info.UnitAmount);
            Assert.Equal("pln", info.Currency);
        }

        [Fact]
        public async Task GetForTarget_without_a_target_id_is_400_and_reads_nothing()
        {
            var result = await Controller().GetForTarget(ContentTargetType.Video, Guid.Empty);

            Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Empty(_prices.Calls);
        }

        [Fact]
        public async Task GetForTarget_without_a_price_is_a_200_with_a_json_null_body_not_a_204()
        {
            var result = await Controller().GetForTarget(ContentTargetType.Collection, Guid.NewGuid());

            var content = Assert.IsType<ContentResult>(result.Result);
            Assert.Equal("null", content.Content);
            Assert.Equal("application/json", content.ContentType);
            Assert.Empty(_stripe.Calls);
        }

        [Fact]
        public async Task GetForTarget_still_returns_the_mapping_when_the_stripe_lookup_fails()
        {
            var target = Guid.NewGuid();
            _prices.Returns[nameof(IContentPriceRepository.GetActiveForTarget)] = Task.FromResult<ContentPriceInfo?>(Mapping(target));
            _stripe.Returns[nameof(IStripeProductsService.GetPriceById)] = Task.FromException<PriceDto>(new InvalidOperationException("stripe down"));

            var result = await Controller().GetForTarget(ContentTargetType.Video, target);

            var info = Assert.IsType<ContentPriceInfo>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.Equal("price_1", info.StripePriceId);
            Assert.Null(info.UnitAmount);
        }

        [Fact]
        public async Task GetForTarget_with_an_unknown_stripe_price_returns_the_mapping_without_an_amount()
        {
            var target = Guid.NewGuid();
            _prices.Returns[nameof(IContentPriceRepository.GetActiveForTarget)] = Task.FromResult<ContentPriceInfo?>(Mapping(target));
            // Recorder default: GetPriceById returns a null PriceDto.

            var result = await Controller().GetForTarget(ContentTargetType.Video, target);

            var info = Assert.IsType<ContentPriceInfo>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.Null(info.UnitAmount);
            Assert.Null(info.Currency);
        }

        [Fact]
        public async Task GetForTarget_asks_for_the_requested_target_type_and_id()
        {
            var target = Guid.NewGuid();

            await Controller().GetForTarget(ContentTargetType.Collection, target);

            var call = Assert.Single(_prices.Calls);
            Assert.Equal(new object?[] { ContentTargetType.Collection, target }, call.Args);
        }
    }
}
