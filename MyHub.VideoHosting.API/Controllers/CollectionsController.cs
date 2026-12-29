using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.DTOs;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Collections;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>Collections (courses): the admin tooling to create/list/rename/delete a collection, assign
    /// and unassign videos, and set its one-time price — plus the anonymous reads the customer course
    /// surface needs. The model/migration/resolver/webhook already treat a collection as a purchasable
    /// target (ContentTargetType.Collection) identical to a video, so nothing here re-implements checkout,
    /// entitlement grant, or access — pricing goes through the same one-time ContentPrice path as a video.
    /// Admin gating mirrors the other admin API controllers (JwtBearer + AdminPolicy); the two GETs are
    /// anonymous because a course catalogue and its price are public browse information (same rationale as
    /// ContentPricesController).</summary>
    [Route("[controller]")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
    [RequireSpaOrigin]
    public class CollectionsController : ControllerBase
    {
        private readonly ICollectionService _collections;
        private readonly R2Options _r2;
        private readonly ILogger<CollectionsController> _logger;

        public CollectionsController(ICollectionService collections, R2Options r2, ILogger<CollectionsController> logger)
        {
            _collections = collections;
            _r2 = r2;
            _logger = logger;
        }

        // Public poster URL served ungated by the media Worker (thumbnails/{name}); mirrors BlobsController.
        private string? ThumbnailUrl(string? thumbnailName)
        {
            if (string.IsNullOrWhiteSpace(thumbnailName) || string.IsNullOrWhiteSpace(_r2.PublicBaseUrl))
                return null;
            return $"{_r2.PublicBaseUrl.TrimEnd('/')}/thumbnails/{thumbnailName}";
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<ActionResult<IReadOnlyList<CollectionDto>>> GetAll()
        {
            return Ok(await _collections.GetAllAsync());
        }

        [HttpGet("{id:guid}")]
        [AllowAnonymous]
        public async Task<ActionResult<CollectionDetailsDto>> GetById(Guid id)
        {
            var res = await _collections.GetByIdAsync(id);
            if (res == null) return NotFound("Collection not found");
            foreach (var v in res.Videos) v.ThumbnailUrl = ThumbnailUrl(v.ThumbnailName);
            return Ok(res);
        }

        [HttpPost]
        public async Task<ActionResult<CollectionDto>> Create([FromBody] CreateCollectionRequest body)
        {
            if (body == null || string.IsNullOrWhiteSpace(body.Name))
                return BadRequest("Name is required");
            var created = await _collections.CreateAsync(body.Name.Trim(), body.Description?.Trim());
            return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> Rename(Guid id, [FromBody] RenameCollectionRequest body)
        {
            if (body == null || string.IsNullOrWhiteSpace(body.Name))
                return BadRequest("Name is required");
            var ok = await _collections.RenameAsync(id, body.Name.Trim(), body.Description?.Trim());
            return ok ? NoContent() : NotFound("Collection not found");
        }

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> Delete(Guid id)
        {
            try
            {
                var ok = await _collections.DeleteAsync(id);
                return ok ? NoContent() : NotFound("Collection not found");
            }
            catch (Exception ex)
            {
                // Deleting deactivates the price, which can hit Stripe. Surface a clean 400.
                _logger.LogError(ex, "Delete collection {CollectionId} failed", id);
                return BadRequest($"Could not delete the collection: {ex.Message}");
            }
        }

        [HttpPost("{id:guid}/videos/{videoId:guid}")]
        public async Task<IActionResult> AssignVideo(Guid id, Guid videoId)
        {
            var outcome = await _collections.AssignVideoAsync(id, videoId);
            return outcome switch
            {
                CollectionAssignOutcome.Ok => NoContent(),
                CollectionAssignOutcome.CollectionNotFound => NotFound("Collection not found"),
                CollectionAssignOutcome.VideoNotFound => NotFound("Video not found"),
                _ => StatusCode(500),
            };
        }

        [HttpDelete("{id:guid}/videos/{videoId:guid}")]
        public async Task<IActionResult> UnassignVideo(Guid id, Guid videoId)
        {
            var outcome = await _collections.UnassignVideoAsync(id, videoId);
            return outcome switch
            {
                CollectionAssignOutcome.Ok => NoContent(),
                CollectionAssignOutcome.CollectionNotFound => NotFound("Collection not found"),
                CollectionAssignOutcome.VideoNotFound => NotFound("Video not found"),
                _ => StatusCode(500),
            };
        }

        [HttpPut("{id:guid}/price")]
        public async Task<IActionResult> SetPrice(Guid id, [FromBody] OneTimePriceInfo body)
        {
            try
            {
                var outcome = await _collections.SetPriceAsync(id, body);
                return outcome switch
                {
                    CollectionSetPriceOutcome.Ok => NoContent(),
                    CollectionSetPriceOutcome.NotFound => NotFound("Collection not found"),
                    CollectionSetPriceOutcome.PriceRequired => BadRequest("A one-time price (amount + currency) is required."),
                    CollectionSetPriceOutcome.PaymentsNotConfigured => BadRequest("Payments are not configured for this deployment (no Stripe product to attach the price to)."),
                    // Machine-readable code (the panel switches on body.code) plus the applicable floor, so
                    // the admin is told what to type instead of meeting a raw Stripe string as the buyer.
                    CollectionSetPriceOutcome.PriceBelowStripeMinimum => BadRequest(new
                    {
                        code = StripeMinimumChargePolicy.BelowMinimumCode,
                        message = StripeMinimumChargePolicy.DescribeMinimum(body?.Currency)
                    }),
                    _ => StatusCode(500),
                };
            }
            catch (Exception ex)
            {
                // Price creation hits Stripe (e.g. payments disabled / merchant not onboarded). Clean 400.
                _logger.LogError(ex, "SetPrice failed for collection {CollectionId}", id);
                return BadRequest($"Could not set the collection price: {ex.Message}");
            }
        }

        [HttpDelete("{id:guid}/price")]
        public async Task<IActionResult> RemovePrice(Guid id)
        {
            try
            {
                var ok = await _collections.RemovePriceAsync(id);
                return ok ? NoContent() : NotFound("Collection not found");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "RemovePrice failed for collection {CollectionId}", id);
                return BadRequest($"Could not remove the collection price: {ex.Message}");
            }
        }
    }
}
