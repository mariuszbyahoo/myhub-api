using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Admin-only operational status of the comment-moderation seam.
    ///
    /// <para>This endpoint exists because moderation FAILS OPEN: if the key is missing, rejected or the
    /// provider is down, comments keep flowing unmoderated and the only signal is one [WRN] in the log.
    /// A static "moderation enabled/disabled" label in the UI would be a guess that goes stale the moment
    /// a key is rotated or revoked — so the admin badge reads its state from a live probe instead.</para>
    /// </summary>
    [ApiController]
    [Route("api/admin/moderation")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
    [RequireSpaOrigin]
    public class AdminModerationController : ControllerBase
    {
        private readonly IContentModerationService _moderation;
        private readonly IInstanceSecretStore _secrets;

        public AdminModerationController(IContentModerationService moderation, IInstanceSecretStore secrets)
        {
            _moderation = moderation;
            _secrets = secrets;
        }

        /// <summary>
        /// GET /api/admin/moderation/status →
        /// { configured: bool, status: "active" | "inactive",
        ///   reason: null | "no-key" | "key-rejected" | "unreachable", model }
        ///
        /// <para><c>configured</c> is what the admin badge colours itself from (green/red); <c>status</c>
        /// and <c>reason</c> carry the finer liveness detail for the tooltip. The payload NEVER contains
        /// the API key, any prefix of it, or its length — only the model name, which is not a secret.</para>
        /// </summary>
        [HttpGet("status")]
        public async Task<IActionResult> GetStatus(CancellationToken ct)
            => Ok(await _moderation.GetStatusAsync(ct));

        /// <summary>
        /// PUT /api/admin/moderation/api-key — body <c>{ apiKey }</c>. Stores the client's own OpenAI key
        /// for THIS instance, encrypted; it then takes precedence over the operator's <c>OPENAI_API_KEY</c>
        /// env var for both moderation and translation.
        ///
        /// <para>WRITE-ONLY: 204 on success, and no response body ever carries the key, a prefix, a suffix,
        /// its length or a hash. An admin session is one credential-stuffing away from the client's OpenAI
        /// billing, so the panel is allowed to know the STATE of the key and never its value.</para>
        ///
        /// <para>The candidate is probed against the provider BEFORE it is persisted, so a typo'd key is
        /// rejected at save time rather than stored and discovered on the next status poll:</para>
        /// <list type="bullet">
        /// <item>400 <c>{ code: "api-key-required" }</c> — empty body/value.</item>
        /// <item>400 <c>{ code: "key-rejected" }</c> — the provider refused it (401/403). NOT stored.</item>
        /// <item>503 <c>{ code: "provider-unreachable" }</c> — the probe could not reach OpenAI, so the key
        /// is unverified. NOT stored: silently accepting it would be indistinguishable, to the admin, from
        /// a verified save, and this is retryable in a minute. (Judgement call — the ticket only mandates
        /// refusing a REJECTED key.)</item>
        /// </list>
        /// </summary>
        [HttpPut("api-key")]
        public async Task<IActionResult> SetApiKey([FromBody] SetModerationApiKeyRequest request, CancellationToken ct)
        {
            var apiKey = request?.ApiKey?.Trim();
            if (string.IsNullOrWhiteSpace(apiKey))
                return BadRequest(new { code = "api-key-required" });

            var probe = await _moderation.ProbeKeyAsync(apiKey, ct);
            if (probe.Reason == ModerationStatus.ReasonKeyRejected)
                return BadRequest(new { code = "key-rejected" });
            if (probe.Reason == ModerationStatus.ReasonUnreachable)
                return StatusCode(503, new { code = "provider-unreachable" });

            await _secrets.SetAsync(
                InstanceSecretNames.OpenAIApiKey,
                apiKey,
                User.FindFirstValue(ClaimTypes.NameIdentifier),
                ct);

            // The cached probe belongs to the PREVIOUS key; leaving it would report the old key's health
            // for up to the cache TTL right after a successful save.
            _moderation.InvalidateStatusCache();
            return NoContent();
        }

        /// <summary>
        /// DELETE /api/admin/moderation/api-key — clears the stored per-instance key. Behaviour falls back
        /// to the <c>OpenAI:ApiKey</c> configuration value, so the showcase instance (which stores nothing)
        /// is unaffected and a client who clears their key returns to the operator's key rather than to no
        /// moderation. Idempotent: 204 whether or not a key was stored.
        /// </summary>
        [HttpDelete("api-key")]
        public async Task<IActionResult> DeleteApiKey(CancellationToken ct)
        {
            await _secrets.DeleteAsync(InstanceSecretNames.OpenAIApiKey, ct);
            _moderation.InvalidateStatusCache();
            return NoContent();
        }

        /// <summary>
        /// Request body for PUT api-key. Write-only: there is deliberately no matching response DTO, and
        /// no [Required] attribute — automatic model validation would answer a blank key with a
        /// ProblemDetails page instead of the machine-readable <c>{ code: "api-key-required" }</c> the
        /// admin panel switches on.
        /// </summary>
        public class SetModerationApiKeyRequest
        {
            public string? ApiKey { get; set; }
        }
    }
}
