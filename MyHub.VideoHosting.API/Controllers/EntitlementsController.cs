using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>Read-only access to the authenticated user's own lifetime entitlements (owned content).</summary>
    [Route("[controller]")]
    [ApiController]
    public class EntitlementsController : ControllerBase
    {
        private readonly IEntitlementRepository _entitlementRepo;

        public EntitlementsController(IEntitlementRepository entitlementRepo)
        {
            _entitlementRepo = entitlementRepo;
        }

        [HttpGet("mine")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        public async Task<ActionResult<IReadOnlyList<EntitlementInfo>>> GetMine()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();
            var res = await _entitlementRepo.GetUserEntitlements(userId);
            return Ok(res);
        }
    }
}
