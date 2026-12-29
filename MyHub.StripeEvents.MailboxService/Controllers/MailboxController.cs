using MassTransit;
using Microsoft.AspNetCore.Mvc;
using System.Text;

namespace MyHub.StripeEvents.MailboxService.Controllers
{
    [Route("")]
    [ApiController]
    public class MailboxController : ControllerBase
    {
        /// <summary>
        /// Upper bound on a webhook body. Stripe event payloads are a few KB (the object snapshot, not its
        /// expanded children); anything near this is not a Stripe event.
        /// </summary>
        public const int MaxBodyBytes = 256 * 1024;

        /// <summary>Name of the rate-limiter policy on <c>POST /</c> (see Program).</summary>
        public const string RateLimitPolicy = "stripe-webhook";

        private readonly IPublishEndpoint _publishEndpoint;
        private readonly StripeWebhookSecret _secret;
        private readonly TimeProvider _time;
        private readonly ILogger<MailboxController> _logger;

        public MailboxController(IPublishEndpoint publishEndpoint, StripeWebhookSecret secret, TimeProvider time, ILogger<MailboxController> logger)
        {
            _publishEndpoint = publishEndpoint;
            _secret = secret;
            _time = time;
            _logger = logger;
        }

        // KAN-172: verified at the EDGE. Before, this published every request body verbatim and returned 200,
        // so a scanner's "1=1" POST travelled to the API, threw on the null signature, was retried, faulted
        // and e-mailed the operator the raw body — weekly. Now only a Stripe-signed event is published:
        //   * secret not configured  -> 503 (fail closed; Stripe retries, nothing unverified gets through)
        //   * body over MaxBodyBytes -> 413
        //   * missing/invalid signature, unparseable body -> 400, nothing published
        //   * verified               -> VerifiedStripeEvent published, 200
        // Rejections log the source IP and the reason only — never the body, never the header value.
        [HttpPost("")]
        [RequestSizeLimit(MaxBodyBytes)]
        [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(RateLimitPolicy)]
        public async Task<IActionResult> ReceiveStripeEvent()
        {
            var sourceIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            if (!_secret.IsConfigured)
            {
                _logger.LogError("Stripe webhook from {SourceIp} refused with 503: the signing secret '{KeyName}' is not configured, so the event cannot be verified.", sourceIp, _secret.KeyName);
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var payload = await ReadBodyAsync(HttpContext.Request, HttpContext.RequestAborted);
            if (payload == null)
            {
                _logger.LogInformation("Stripe webhook from {SourceIp} rejected with 413: body larger than {MaxBodyBytes} bytes.", sourceIp, MaxBodyBytes);
                return StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            var rejection = StripeEdgeVerifier.Verify(payload, Request.Headers["Stripe-Signature"], _secret.Value!, _time.GetUtcNow(), out var verified);
            if (rejection != EdgeRejection.None)
            {
                _logger.LogInformation("Stripe webhook from {SourceIp} rejected with 400: {Reason}.", sourceIp, rejection);
                return BadRequest();
            }

            await _publishEndpoint.Publish(verified!);
            _logger.LogInformation("Stripe event {EventId} ({EventType}) verified and published.", verified!.EventId, verified.Type);
            return Ok("Event received.");
        }

        // Reads the exact request bytes once, capped at MaxBodyBytes (returns null past the cap). The cap is
        // enforced here as well as by [RequestSizeLimit], which a host without IHttpMaxRequestBodySizeFeature
        // (or a chunked body) would not stop.
        internal static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
        {
            if (request.ContentLength > MaxBodyBytes) return null;

            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxBodyBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
    }
}
