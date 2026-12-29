using MyHub.StripeEvents.DTOs;
using MyHub.VideoHosting.Contracts.Email;
using MyHub.VideoHosting.Contracts.Repositories;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    /// <summary>
    /// Alerts on billing events that <see cref="StripeMessageReceiver"/> gave up on. MassTransit publishes a
    /// <see cref="Fault{T}"/> once a message has finally faulted (retries exhausted, or an
    /// <see cref="UnprocessableBillingEventException"/> the retry policy ignores) — the same moment it moves the
    /// message to <c>StripeMessageReceiver_error</c>. Every such message may be a paid-but-no-access customer.
    ///
    /// KAN-172: only a SIGNATURE-VERIFIED event can fault any more — a probe or any other unverifiable body is
    /// acked by the consumer (<see cref="StripeEventRejectedException"/>) or refused by the mailbox. The alert
    /// carries identifiers only — event id, type, connected account, customer e-mail — and NEVER the raw body
    /// or the event JSON (customer data, and previously the scanner's payload).
    ///
    /// OBSERVABILITY ONLY: never retries, re-processes or touches billing. It logs Critical, then e-mails the
    /// operator. The send is guarded so a mail failure can neither lose the log line nor fault this consumer
    /// (a throw here would be retried by the bus policy and re-send the alert).
    /// </summary>
    public class StripeEventFaultConsumer : IConsumer<Fault<VerifiedStripeEvent>>, IConsumer<Fault<StripeEventDTO>>
    {
        private readonly IServiceScopeFactory _serviceScopeFactory;
        private readonly ILogger _logger;
        private readonly string? _adminEmail;
        private readonly string? _websiteName;

        public StripeEventFaultConsumer(IServiceScopeFactory serviceScopeFactory, IConfiguration configuration, ILogger<StripeEventFaultConsumer> logger)
        {
            _serviceScopeFactory = serviceScopeFactory;
            _logger = logger;
            _adminEmail = configuration.GetValue<string>("AdminEmail");
            _websiteName = configuration.GetValue<string>("WebsiteName");
        }

        public Task Consume(ConsumeContext<Fault<VerifiedStripeEvent>> context)
        {
            var message = context.Message.Message;
            var summary = Summarise(message?.PayloadJson);
            summary.EventId ??= message?.EventId;
            summary.Type ??= message?.Type;
            summary.Account ??= message?.Account;
            return Alert(context.Message, summary);
        }

        // Legacy raw message (queued before the KAN-172 deploy). It only faults after it verified, so its body
        // is a genuine Stripe event — but it is still summarised, never forwarded.
        public Task Consume(ConsumeContext<Fault<StripeEventDTO>> context)
        {
            var message = context.Message.Message;
            var summary = Summarise(message?.JsonRequestBody);
            summary.EventId ??= message?.StripeEventId;
            return Alert(context.Message, summary);
        }

        private async Task Alert(Fault fault, EventSummary summary)
        {
            var exceptions = fault.Exceptions == null || fault.Exceptions.Length == 0
                ? "(none recorded)"
                : string.Join(" | ", fault.Exceptions.Select(e => $"{e.ExceptionType}: {e.Message}"));
            var customerEmail = await LookupCustomerEmail(summary.CustomerId);

            // The log line first and unconditionally — it is the record that survives a broken mailer.
            _logger.LogCritical(
                "Billing event FAULTED to the error queue — a customer may have paid without receiving access. " +
                "Stripe event {EventId} (type {EventType}, account {Account}, customer {CustomerId} / {CustomerEmail}). " +
                "FaultId {FaultId}, faulted message {FaultedMessageId}, faulted at {FaultTimestamp:o} (alert consumed at {ConsumedAt:o}). " +
                "Exceptions: {Exceptions}.",
                summary.EventId ?? "(unknown)", summary.Type ?? "(unknown)", summary.Account ?? "(none)", summary.CustomerId ?? "(none)", customerEmail ?? "(unknown)",
                fault.FaultId, fault.FaultedMessageId, fault.Timestamp, DateTime.UtcNow, exceptions);

            if (string.IsNullOrWhiteSpace(_adminEmail))
            {
                _logger.LogError($"AdminEmail is not configured; no operator e-mail sent for faulted billing event {fault.FaultId}.");
                return;
            }

            try
            {
                // Resolved here, inside the guard: the IEmailService factory itself throws when SMTP config
                // is missing, which must not take the consumer down either.
                using (var scope = _serviceScopeFactory.CreateScope())
                {
                    var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
                    var sent = await emailService.SendEmailAsync(_adminEmail,
                        $"[{_websiteName}] Billing event faulted — manual action needed",
                        "A payment webhook could not be processed and was moved to the error queue. The customer may have paid without receiving access. The Stripe reconciliation job retries unprocessed events from the last few days; check the logs if it keeps failing.",
                        $"Stripe event id: {summary.EventId ?? "(unknown)"}. Type: {summary.Type ?? "(unknown)"}. Connected account: {summary.Account ?? "(none)"}. " +
                        $"Customer: {summary.CustomerId ?? "(none)"} ({customerEmail ?? "e-mail unknown"}). " +
                        $"Faulted at (UTC): {fault.Timestamp:o}. FaultId: {fault.FaultId}. Faulted message id: {fault.FaultedMessageId}. Exceptions: {exceptions}.",
                        _websiteName ?? string.Empty);
                    if (!sent) _logger.LogError($"Operator e-mail for faulted billing event {fault.FaultId} was not sent (IEmailService returned false).");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Failed to send operator e-mail for faulted billing event {fault.FaultId}; the Critical log entry above is the only alert.");
            }
        }

        // Best-effort: the alert must go out even when the user lookup cannot run.
        private async Task<string?> LookupCustomerEmail(string? customerId)
        {
            if (string.IsNullOrWhiteSpace(customerId)) return null;
            try
            {
                using var scope = _serviceScopeFactory.CreateScope();
                var users = scope.ServiceProvider.GetService<IUsersRepository>();
                if (users == null) return null;
                return (await users.GetUserByStripeCustomerId(customerId))?.UserEmail;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, $"Could not look up the e-mail of Stripe customer {customerId} for a fault alert.");
                return null;
            }
        }

        internal sealed class EventSummary
        {
            public string? EventId { get; set; }
            public string? Type { get; set; }
            public string? Account { get; set; }
            public string? CustomerId { get; set; }
        }

        /// <summary>
        /// Identifiers only, read defensively from the event JSON: <c>id</c>, <c>type</c>, <c>account</c> and
        /// <c>data.object.customer</c> (an id, or an expanded object's id). Never throws.
        /// </summary>
        internal static EventSummary Summarise(string? json)
        {
            var summary = new EventSummary();
            if (string.IsNullOrWhiteSpace(json)) return summary;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return summary;
                summary.EventId = ReadString(root, "id");
                summary.Type = ReadString(root, "type");
                summary.Account = ReadString(root, "account");
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("object", out var obj) && obj.ValueKind == JsonValueKind.Object
                    && obj.TryGetProperty("customer", out var customer))
                {
                    summary.CustomerId = customer.ValueKind switch
                    {
                        JsonValueKind.String => customer.GetString(),
                        JsonValueKind.Object => ReadString(customer, "id"),
                        _ => null
                    };
                }
            }
            catch (JsonException)
            {
                // Not JSON: nothing to summarise. Still alerted on, with the fault metadata only.
            }
            return summary;
        }

        private static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }
}
