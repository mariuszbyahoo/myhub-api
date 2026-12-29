using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.DTOs;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using MyHub.VideoHosting.API.Auth;
using Microsoft.AspNetCore.Mvc;
using Stripe;
using System;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace MyHub.VideoHosting.API.Controllers
{
    [Route("[controller]")]
    [ApiController]
    [RequireSpaOrigin]
    public class UsersController : ControllerBase
    {
        private readonly IUsersService _usersSrv;
        private readonly ICheckoutService _checkoutSrv;
        private readonly IWithdrawalService _withdrawalSrv;
        private readonly ISettingsService _settingsSrv;
        private readonly ILogger<UsersController> _logger;

        public UsersController(IUsersService usersService, ICheckoutService checkoutSrv,
            IWithdrawalService withdrawalSrv, ISettingsService settingsSrv, ILogger<UsersController> logger)
        {
            _usersSrv = usersService;
            _checkoutSrv = checkoutSrv;
            _withdrawalSrv = withdrawalSrv;
            _settingsSrv = settingsSrv;
            _logger = logger;
        }

        /// <summary>The largest page of the admin users list.</summary>
        public const int MaxUsersPageSize = 100;

        /// <summary>
        /// One page of users for the admin screen, each with <c>createdAtUtc</c>, <c>emailConfirmedAtUtc</c> and
        /// <c>lastSignInAtUtc</c> (null = unknown). <c>sort</c>: empty or <c>email</c> (default), <c>registered_asc</c>,
        /// <c>registered_desc</c> (unknown registration dates last in both); anything else is a 400. <c>pageSize</c> is 1 to
        /// <see cref="MaxUsersPageSize"/>, else 400. <c>search</c> (any letter case) and <c>role</c> (<c>any</c> or a role
        /// name) filter before paging; <c>role</c> on each user is its role names, comma-separated, in name order.
        /// </summary>
        [HttpGet]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]
        public async Task<ActionResult<IList<MyHubUserDto>>> GetAll(int pageNumber = 1, int pageSize = 10, string search = "", string role = "any", string? sort = null)
        {
            if (pageNumber <= 0 || pageSize <= 0)
            {
                return BadRequest("PageNumber and PageSize must be greater than zero.");
            }
            if (pageSize > MaxUsersPageSize)
            {
                return BadRequest($"PageSize must be at most {MaxUsersPageSize}.");
            }
            if (!UsersSortQuery.TryParse(sort, out var order))
            {
                return BadRequest("Sort must be one of: email, registered_asc, registered_desc.");
            }

            var result = await _usersSrv.GetUsersPaginatedResult(search, pageNumber, pageSize, role, order);

            return Ok(result);
        }

        [HttpGet("IsASubscriber")]
        // Identity derived from the VALIDATED JwtBearer(stac) principal (signature/issuer/audience/
        // lifetime checked by the middleware) — never a parsed, unvalidated token. Canonical pattern:
        // PlaybackController. Previously read nameid from ReadJwtToken(stac) under the cookie gate (IDOR).
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        public async Task<ActionResult<bool>> IsUserASubscriber()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrEmpty(userId))
            {
                return await _usersSrv.IsUserSubscriber(userId);
            }
            return false;
        }

        [HttpGet("SubscriptionDates")]
        // Identity from the VALIDATED JwtBearer(stac) principal (was ReadJwtToken(stac) under the cookie
        // gate — an IDOR: a forged/tampered stac nameid was trusted without signature validation).
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        public async Task<ActionResult<SubscriptionDateRange?>> SubscriptionDates()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrEmpty(userId))
            {
                var res = await _usersSrv.GetSubscriptionDates(userId);
                return res;
            }
            return null;
        }

        /// <summary>
        /// Cancel an order and get the money back. TWO shapes behind one route (see
        /// <see cref="OrderCancellationRequestDto"/>):
        /// a body carrying an entitlementId withdraws from that ONE-TIME content purchase; no body keeps
        /// the pre-existing behaviour of cancelling a pending cooling-off SUBSCRIPTION order.
        /// <para>
        /// Fixes BUG-ORDERCANCEL-500: a one-time buyer used to fall into the subscription path, which
        /// called Hangfire's Delete(null HangfireJobId) and threw — a 500 on what is really a rejection.
        /// Every rejection below is now an explicit 4xx with a stable code, and no path returns a bare bool.
        /// </para>
        /// </summary>
        [HttpPost("OrderCancellation")]
        // ⚠ BILLING-REVIEW: issues a FULL REFUND for the ACTING user (a specific payment on the one-time
        // path, the latest payment on the subscription-order path). Identity comes from the VALIDATED
        // JwtBearer(stac) principal. Previously userId was read from an UNVALIDATED ReadJwtToken(stac)
        // under the cookie gate — a forged/tampered stac nameid could refund + reset ANOTHER user's
        // order (IDOR with financial impact). Ownership of the entitlement is re-checked in the query.
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        [ProducesResponseType(typeof(OrderCancellationResponseDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(OrderCancellationResponseDto), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(OrderCancellationResponseDto), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(OrderCancellationResponseDto), StatusCodes.Status409Conflict)]
        [ProducesResponseType(typeof(OrderCancellationResponseDto), StatusCodes.Status502BadGateway)]
        public async Task<IActionResult> OrderCancellation(
            // EmptyBodyBehavior.Allow: under [ApiController] a [FromBody] parameter is mandatory by
            // default and a bodyless POST would 400. The existing SPA call sends no body at all, so
            // allowing it is what keeps the subscription-order path working unchanged.
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] OrderCancellationRequestDto? request = null)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId))
                return Unauthorized(new OrderCancellationResponseDto(false, "unauthenticated",
                    "The request carried no authenticated user."));

            // ONE-TIME CONTENT PURCHASE: an explicit entitlement id. Required rather than inferred —
            // a buyer can own several entitlements and the refund targets one specific payment.
            if (request?.EntitlementId is Guid entitlementId && entitlementId != Guid.Empty)
            {
                var result = await _withdrawalSrv.WithdrawFromPurchase(userId, entitlementId);
                var body = new OrderCancellationResponseDto(result.Succeeded, result.Code, result.Message,
                    result.EntitlementId, result.WithdrawnAtUtc);

                return result.Outcome switch
                {
                    WithdrawalOutcome.Withdrawn => Ok(body),
                    WithdrawalOutcome.EntitlementNotFound => NotFound(body),
                    // 409: the request is well-formed and authorised, but the current state (already
                    // withdrawn / window closed / mode) makes it impossible.
                    WithdrawalOutcome.AlreadyWithdrawn => Conflict(body),
                    WithdrawalOutcome.WindowElapsed => Conflict(body),
                    WithdrawalOutcome.WithdrawalNotOffered => Conflict(body),
                    // 502, not 4xx: nothing is wrong with the caller's request — the payment provider
                    // failed us. Distinguishing it tells the SPA this one is worth retrying.
                    WithdrawalOutcome.RefundFailed => StatusCode(StatusCodes.Status502BadGateway, body),
                    _ => Conflict(body)
                };
            }

            // PENDING COOLING-OFF SUBSCRIPTION ORDER — mechanics unchanged (delete the deferred-subscription
            // job, refund the order's payment, reset the dates); only the guards and the reply are new.
            var user = await _usersSrv.GetUserById(userId);
            if (user == null)
                return NotFound(new OrderCancellationResponseDto(false, "user_not_found",
                    "No account matches the authenticated user."));

            // THE 500: Hangfire's Delete(null) threw for anyone without a pending deferred subscription —
            // i.e. every one-time buyer who reached this endpoint. No pending order is a REFUSAL, and the
            // reply points at the one-time route so a mis-shaped client call is diagnosable.
            if (string.IsNullOrWhiteSpace(user.HangfireJobId))
            {
                _logger.LogWarning($"OrderCancellation (subscription path) for user {userId} found no pending cooling-off order (HangfireJobId is empty); refusing instead of attempting to delete a null job.");
                return Conflict(new OrderCancellationResponseDto(false, "no_pending_order",
                    "There is no pending subscription order to cancel. To withdraw from a one-time purchase, send its entitlementId."));
            }

            // Shared config, read from the settings singleton that part 1 made the single source of the
            // cooling-off window — no hard-coded 14 anywhere on this path any more.
            var coolingOffDays = CoolingOffPolicy.NormalizeDays(_settingsSrv.Get().CoolingOffDays);

            var jobDeleted = await _usersSrv.DeleteBackgroundJobForUser(userId);
            if (jobDeleted) _logger.LogInformation($"Deferred subscription job for user {userId} deleted successfully (cooling-off window {coolingOffDays} days).");
            else _logger.LogError($"Failed to delete the deferred subscription job for user {userId}; continuing with the refund so the buyer is not left charged.");

            var refunded = await _checkoutSrv.RefundCanceledOrder(userId);
            if (!refunded)
            {
                // Refund first-class: without it the buyer stays charged, so it — not the job deletion —
                // decides success. The old `res && refundRes` reported failure whenever EITHER leg
                // failed, hiding which.
                _logger.LogError($"Full refund for user {userId} FAILED; subscription dates left untouched so the cancellation can be retried.");
                return StatusCode(StatusCodes.Status502BadGateway, new OrderCancellationResponseDto(false,
                    "refund_failed", "The refund could not be completed, so the order was not cancelled. Please try again later."));
            }

            _logger.LogInformation($"Full refund for user {userId} created successfully.");
            var datesReset = await _usersSrv.ResetSubscriptionDates(userId);
            if (!datesReset) _logger.LogWarning($"Subscription dates for user {userId} were not reset (already expired, or no matching customer).");

            return Ok(new OrderCancellationResponseDto(true, "order_cancelled",
                "The pending subscription order was cancelled and refunded."));
        }

        [HttpPost("SubscriptionCancellation")]
        // ⚠ BILLING-REVIEW: CANCELS the acting user's Stripe subscription. Identity now from the VALIDATED
        // JwtBearer(stac) principal (was ReadJwtToken(stac) under the cookie gate — a forged stac nameid
        // could cancel ANOTHER user's subscription). Subscriber role gate preserved.
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "subscriber,Subscriber,SUBSCRIBER")]
        public async Task<IActionResult> SubscriptionCancellation()
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!string.IsNullOrEmpty(userId))
            {
                try
                {
                    var user = await _usersSrv.GetUserById(userId);
                    if (user == null) return BadRequest();
                    // The access period has started and has NOT ended yet. The end comparison was inverted
                    // (End < now), so only an already-expired subscriber could cancel and every active one
                    // got 402 while Stripe kept billing (KAN-175 Finding 1). Same check as StripeCheckoutController.
                    var nowUtc = DateTime.UtcNow;
                    var datesActive = user.SubscriptionStartDateUTC < nowUtc && user.SubscriptionEndDateUTC > nowUtc;
                    var userHasSubscription = await _checkoutSrv.HasUserActiveSubscription(user.StripeCustomerId);
                    if (!datesActive || !userHasSubscription)
                    {
                        return StatusCode(402, new { message = "Subscription already canceled" });
                    }

                    var cancelled = await _checkoutSrv.CancelSubscription(userId);
                    if (!cancelled)
                    {
                        // The provider failed us, not the caller: 502, as OrderCancellation does. The
                        // result used to be ignored, so a failed cancel still answered 200.
                        _logger.LogError($"Subscription cancellation for user {userId} FAILED at the payment provider (traceId {HttpContext.TraceIdentifier}).");
                        return StatusCode(StatusCodes.Status502BadGateway, new
                        {
                            message = "The subscription could not be cancelled. Please try again later.",
                            traceId = HttpContext.TraceIdentifier
                        });
                    }

                    _logger.LogInformation($"Subscription cancellation for user {userId} completed successfully");
                }
                catch (Exception ex)
                {
                    _logger.LogError($"An exception occured when cancelling subscription for user: {userId}: {ex.Message}, {ex.StackTrace}, {ex.InnerException}, {ex.HResult}");
                    return BadRequest();
                }

                return Ok();
            }
            return BadRequest();
        }

        [HttpGet("GetAllUsersExcel")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]
        public async Task<IActionResult> GetAllUsersExcel()
        {
            var users = await _usersSrv.GetAllUsers();
            MemoryStream? excelStream = null;

            try
            {
                excelStream = await _usersSrv.GenerateExcelFile(users);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, ex.Message);
                return BadRequest("Failed to generate Excel file. Inspect logs.");
            }

            if (excelStream != null)
            {
                return File(excelStream.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "users.xlsx");
            }

            return BadRequest("Failed to generate Excel file. Inspect logs.");
        }

        [HttpGet("GetAllUsersJson")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]
        public async Task<IActionResult> GetAllUsersJson()
        {
            var users = await _usersSrv.GetAllUsers();
            // Every date in ISO 8601 UTC, independent of the server culture. A never-subscribed user (SubscriptionPolicy.IsSentinel)
            // has no invoice period: null, not "0001-01-01T00:00:00.0000000Z".
            var usersDTOs = users.Select(u => new MyHubUserDownloadDTO(u.UserEmail,
                u.Role, u.IsActive ? "Yes" : "No", SubscriptionPolicy.IsSentinel(u.SubscriptionStartDateUTC) ? null : UtcTimestamp.ToIso(u.SubscriptionStartDateUTC),
                SubscriptionPolicy.IsSentinel(u.SubscriptionEndDateUTC) ? null : UtcTimestamp.ToIso(u.SubscriptionEndDateUTC), u.StripeCustomerId)
            {
                CreatedAtUtc = UtcTimestamp.ToIso(u.CreatedAtUtc),
                EmailConfirmedAtUtc = UtcTimestamp.ToIso(u.EmailConfirmedAtUtc),
                LastSignInAtUtc = UtcTimestamp.ToIso(u.LastSignInAtUtc),
                FirstName = u.Address?.FirstName ?? "",
                LastName = u.Address?.LastName ?? "",
                Street = u.Address?.Street ?? "",
                HouseNo = u.Address?.HouseNo ?? "",
                AppartmentNo = u.Address?.AppartmentNo?.ToString(CultureInfo.InvariantCulture) ?? "",
                PostCode = u.Address?.PostCode ?? "",
                City = u.Address?.City ?? "",
                Country = u.Address?.Country ?? "",
            });
            var json = JsonSerializer.Serialize(usersDTOs);
            return File(Encoding.UTF8.GetBytes(json), "application/json", "users.json");
        }
    }
}
