using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// The signed-in user's own profile. Currently just DisplayName — the public author label on comments.
    ///
    /// <para>Deliberately a plain DB profile field, NOT a token claim: reading it at projection time means
    /// a rename takes effect immediately on every existing comment, and shipping it required no change to
    /// JWT issuance or the IdP (that identity work stays deferred).</para>
    /// </summary>
    [ApiController]
    [Route("api/profile")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [RequireSpaOrigin]
    public class ProfileController : ControllerBase
    {
        /// <summary>Bounds chosen so a name is renderable and can't be used as a message board.</summary>
        public const int MinLength = 2;
        public const int MaxLength = 40;

        private readonly AppDbContext _db;

        public ProfileController(AppDbContext db) => _db = db;

        public class DisplayNameResponse
        {
            public string? DisplayName { get; set; }
        }

        public class SetDisplayNameRequest
        {
            public string? DisplayName { get; set; }
        }

        /// <summary>GET the caller's current display name (null when never set).</summary>
        [HttpGet("display-name")]
        public async Task<IActionResult> GetDisplayName(CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)?.ToLowerInvariant();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var name = await _db.Users.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => u.DisplayName)
                .FirstOrDefaultAsync(ct);

            return Ok(new DisplayNameResponse { DisplayName = name });
        }

        /// <summary>
        /// Set (or clear, by sending null/empty) the caller's display name. Only ever writes the CALLER's
        /// own row — the id comes from the token, never from the body.
        /// </summary>
        [HttpPut("display-name")]
        public async Task<IActionResult> SetDisplayName([FromBody] SetDisplayNameRequest body, CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)?.ToLowerInvariant();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();
            if (body == null) return BadRequest("A body is required");

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user == null) return NotFound("User not found");

            var name = body.DisplayName?.Trim();

            if (string.IsNullOrWhiteSpace(name))
            {
                user.DisplayName = null; // cleared -> falls back to the email local part
                await _db.SaveChangesAsync(ct);
                return Ok(new DisplayNameResponse { DisplayName = null });
            }

            var error = Validate(name);
            if (error != null) return BadRequest(error);

            user.DisplayName = name;
            await _db.SaveChangesAsync(ct);
            return Ok(new DisplayNameResponse { DisplayName = name });
        }

        /// <summary>
        /// Display-name rules. The "@" ban is the load-bearing one: the author label is public, so a name
        /// containing "@" would let a user voluntarily publish an address through the field we built
        /// specifically to keep addresses out of the response.
        /// </summary>
        public static string? Validate(string name)
        {
            if (name.Length < MinLength) return $"Display name must be at least {MinLength} characters.";
            if (name.Length > MaxLength) return $"Display name must be at most {MaxLength} characters.";
            if (name.Contains('@')) return "Display name cannot contain '@'.";
            if (name.Any(char.IsControl)) return "Display name cannot contain control characters.";
            return null;
        }
    }
}
