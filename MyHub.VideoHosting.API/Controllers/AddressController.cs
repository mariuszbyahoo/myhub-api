using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MyHub.VideoHosting.API.Controllers
{
    [Route("[controller]")]
    [ApiController]
    // Identity from the VALIDATED JwtBearer(stac) principal. Previously gated on the Identity cookie
    // while deriving the userId from an UNVALIDATED ReadJwtToken(stac) (AccessTokenService.GetUserIdFromToken)
    // — a forged stac nameid could read/overwrite ANOTHER user's invoice address (IDOR on PII).
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [RequireSpaOrigin]
    public class AddressController : ControllerBase
    {
        private readonly IAddressService _addressService;

        public AddressController(IAddressService addressService)
        {
            _addressService = addressService;
        }

        [HttpGet]
        public async Task<ActionResult<InvoiceAddressDto>> GetByUserId()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return new StatusCodeResult(401);
            var address = await _addressService.GetAddress(userId);
            return Ok(address);
        }

        [HttpPut]
        public async Task<ActionResult<InvoiceAddressDto>> UpsertAddress([FromBody] InvoiceAddressDto newAddress)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return new StatusCodeResult(401);
            // Store keyed to the acting user only — ignore any client-supplied UserId on the body.
            newAddress.UserId = userId.ToLowerInvariant();
            var res = await _addressService.UpsertAddress(newAddress);
            // 0 = body id unknown or owned by another user; 404 either way so existence is not revealed.
            if (res == 0) return NotFound();
            return Ok(res);
        }
    }
}
