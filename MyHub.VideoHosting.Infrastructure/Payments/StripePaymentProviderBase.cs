using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Checkout;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Payments
{
    /// <summary>
    /// Shared Stripe implementation of <see cref="IPaymentProvider"/>. Concrete providers
    /// (<see cref="StripeConnectPaymentProvider"/>, <see cref="StripeStandalonePaymentProvider"/>)
    /// differ ONLY in three policy hooks — which <see cref="RequestOptions"/> to send (the connect
    /// account, if any), whether a platform application fee applies, and which events belong to the
    /// deploy. Everything else (the exact checkout / cooling-off / VAT×1.23 fee math / refund /
    /// cancel / webhook-verify semantics) is moved here verbatim from the old CheckoutService /
    /// StripeMessageReceiver so behaviour is preserved. ⚠ BILLING-REVIEW.
    /// </summary>
    public abstract class StripePaymentProviderBase : IPaymentProvider
    {
        private readonly string _stripeApiSecretKey;
        private readonly string _webhookSigningKey;
        private readonly ApplicationFeeWrapper _applicationFeeWrapper;
        private readonly IStripeProductsService _stripeProductsService;
        private readonly string _clientUrl;
        protected readonly ILogger _logger;

        protected StripePaymentProviderBase(
            StripeSecretKeyWrapper secretKeyWrapper,
            StripeWebhookSigningKeyWrapper webhookSigningKeyWrapper,
            ApplicationFeeWrapper applicationFeeWrapper,
            IStripeProductsService stripeProductsService,
            IConfiguration configuration,
            ILogger logger)
        {
            _stripeApiSecretKey = secretKeyWrapper.Value;
            _webhookSigningKey = webhookSigningKeyWrapper.Value;
            _applicationFeeWrapper = applicationFeeWrapper;
            _stripeProductsService = stripeProductsService;
            _clientUrl = configuration.GetValue<string>("ClientUrl");
            _logger = logger;
        }

        public abstract PaymentMode Mode { get; }

        public virtual bool IsEnabled => true;

        // ---- Policy hooks the subclasses supply ----

        /// <summary>Whether a platform application fee is applied (Connect: yes; Standalone: no).</summary>
        protected abstract bool AppliesPlatformFee { get; }

        /// <summary>RequestOptions for this deploy's own API calls (Connect: {StripeAccount}; Standalone: null).</summary>
        protected abstract RequestOptions? BuildRequestOptions();

        /// <summary>RequestOptions for an incoming event's account (Connect: {StripeAccount=eventAccountId}; Standalone: null).</summary>
        protected abstract RequestOptions? BuildRequestOptionsForEvent(string? eventAccountId);

        /// <summary>Whether the provider is configured enough to create a session (Connect: needs a connected account).</summary>
        protected abstract bool CanCreateSession();

        public abstract bool EventBelongsToThisDeploy(string? eventAccountId);

        // ---- Shared Stripe operations (moved verbatim, fee application gated by AppliesPlatformFee) ----

        // Statuses that count as a live subscription. "trialing" is included because the deferred
        // cooling-off subscription spends its whole first (already paid) period in a trial; filtering on
        // "active" alone answered "no subscription" for exactly those buyers (KAN-175 / KAN-185).
        // canceled / incomplete_expired / unpaid (and anything else) do not count.
        private static readonly HashSet<string> LiveSubscriptionStatuses =
            new(StringComparer.OrdinalIgnoreCase) { "active", "trialing" };

        public async Task<bool> HasActiveSubscriptionAsync(string customerId)
        {
            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            // Stripe's list filter takes a single status, so list without one (Stripe then omits
            // canceled subscriptions) and filter here.
            var options = new SubscriptionListOptions
            {
                Customer = customerId,
                Limit = 100,
            };

            var service = new SubscriptionService();
            StripeList<Subscription> subscriptions = await service.ListAsync(options, BuildRequestOptions());

            return subscriptions.Data.Any(s => s.Status != null && LiveSubscriptionStatuses.Contains(s.Status));
        }

        // ⚠ BILLING-REVIEW: authoritative period source. dahlia (2026-06-24) removed
        // current_period_start/end from the Subscription object and moved them to the subscription
        // ITEM (subscription.items.data[].current_period_*). It was never reliable on the invoice line.
        // Both grant paths (renewal + reconciliation) read the period from here so they don't depend on
        // the restructured invoice payload.
        public async Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId)
        {
            if (string.IsNullOrWhiteSpace(subscriptionId)) return null;
            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            try
            {
                var sub = await new SubscriptionService().GetAsync(subscriptionId, requestOptions: BuildRequestOptionsForEvent(eventAccountId));
                return ToPeriod(sub);
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, $"Failed to fetch subscription {subscriptionId} to resolve its current period.");
                return null;
            }
        }

        public async Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId)
        {
            if (string.IsNullOrWhiteSpace(customerId)) return null;
            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            var options = new SubscriptionListOptions { Customer = customerId, Limit = 1, Status = "active" };
            try
            {
                var subscriptions = await new SubscriptionService().ListAsync(options, BuildRequestOptions());
                return ToPeriod(subscriptions.Data.FirstOrDefault());
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, $"Failed to list active subscriptions for customer {customerId} during reconciliation.");
                return null;
            }
        }

        // dahlia: current_period_* live on the subscription item. All items of a single subscription
        // share the same period; take the first.
        private SubscriptionPeriod? ToPeriod(Subscription? sub)
        {
            var item = sub?.Items?.Data?.FirstOrDefault();
            if (sub == null || item == null) return null;
            return new SubscriptionPeriod
            {
                SubscriptionId = sub.Id,
                CurrentPeriodStart = item.CurrentPeriodStart,
                CurrentPeriodEnd = item.CurrentPeriodEnd
            };
        }

        public async Task<string> CreateSubscriptionCheckoutAsync(string priceId, string stripeCustomerId, bool hasDeclinedCoolingOffPeriod, string? language = null)
        {
            Session session;
            StripeConfiguration.ApiKey = _stripeApiSecretKey;

            var grossApplicationFee = _applicationFeeWrapper.NettApplicationFee * 1.23m; // hardcoded to use Polish VAT
            if (AppliesPlatformFee)
                _logger.LogInformation($"Gross application fee set to {grossApplicationFee}");

            if (!CanCreateSession())
            {
                _logger.LogError($"Payment provider (mode {Mode}) is not configured to create a session, aborting");
                return string.Empty;
            }

            var requestOptions = BuildRequestOptions();
            var service = new SessionService();

            if (hasDeclinedCoolingOffPeriod)
            {
                var successUrl = $"{_clientUrl}/success?sessionId=";

                successUrl += "{CHECKOUT_SESSION_ID}";

                var options = new SessionCreateOptions
                {
                    Customer = stripeCustomerId,
                    LineItems = new List<SessionLineItemOptions>
                    {
                        new SessionLineItemOptions
                        {
                            Price = priceId,
                            Quantity = 1,
                        },
                    },
                    Mode = "subscription",
                    SuccessUrl = successUrl,
                    CancelUrl = $"{_clientUrl}/cancel",
                };
                // On the SUBSCRIPTION, so that every later invoice event carries it (see Project).
                if (LanguageMetadata(language) is { } languageMetadata)
                    options.SubscriptionData = new SessionSubscriptionDataOptions { Metadata = languageMetadata };
                if (AppliesPlatformFee)
                {
                    options.SubscriptionData ??= new SessionSubscriptionDataOptions();
                    options.SubscriptionData.ApplicationFeePercent = Math.Floor(grossApplicationFee * 100);
                }
                session = service.Create(options, requestOptions);

                return session.Url;
            }
            else
            {
                var successUrl = $"{_clientUrl}/ordersuccess?sessionId=";
                var price = await _stripeProductsService.GetPriceById(priceId);

                if (!price.UnitAmount.HasValue)
                {
                    _logger.LogError($"There is some problem in Stripe with {priceId}, when queried for it's UnitAmount.HasValue - it returned false!");
                    throw new InvalidDataException($"There is some problem in Stripe with {priceId}, when queried for it's UnitAmount.HasValue - it returned false!");
                }
                successUrl += "{CHECKOUT_SESSION_ID}";
                var sessionOptions = new SessionCreateOptions
                {
                    PaymentMethodTypes = new List<string>
                    {
                        "card",
                    },
                    Mode = "payment",
                    Customer = stripeCustomerId,
                    LineItems = new List<SessionLineItemOptions>
                    {
                        new SessionLineItemOptions
                        {
                            PriceData = new SessionLineItemPriceDataOptions
                            {
                                UnitAmount = price.UnitAmount,
                                Currency = price.Currency,
                                ProductData = new SessionLineItemPriceDataProductDataOptions
                                {
                                    Name = "Order for subscription with 14 days cooling off period"
                                }
                            },
                            Quantity = 1,
                        }
                    },
                    PaymentIntentData = new SessionPaymentIntentDataOptions
                    {
                        SetupFutureUsage = "off_session"
                    },
                    SuccessUrl = successUrl,
                    CancelUrl = $"{_clientUrl}/cancel",
                    Metadata = LanguageMetadata(language)
                };
                if (AppliesPlatformFee)
                {
                    var applicationFeeAmount = (long)Math.Round(price.UnitAmount.Value * (double)grossApplicationFee);
                    sessionOptions.PaymentIntentData.ApplicationFeeAmount = applicationFeeAmount;
                }
                var sessionService = new SessionService();
                session = sessionService.Create(sessionOptions, requestOptions);

                return session.Url;
            }
        }

        // ⚠ BILLING-REVIEW: one-time content checkout. mode=payment with the ContentPrice's Stripe
        // price id as the SINGLE line item, so the webhook's ListLineItems fetch resolves it back to a
        // ContentPrice and grants an entitlement. Deliberately NO SetupFutureUsage and NO subscription
        // data (that is the cooling-off flow). Platform fee applied only when the provider applies one
        // (Connect), mirroring the subscription checkout.
        public async Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string stripeCustomerId, bool waiverAccepted = false)
        {
            StripeConfiguration.ApiKey = _stripeApiSecretKey;

            if (!CanCreateSession())
            {
                _logger.LogError($"Payment provider (mode {Mode}) is not configured to create a session, aborting one-time content checkout");
                return string.Empty;
            }

            var requestOptions = BuildRequestOptions();
            var successUrl = $"{_clientUrl}/ordersuccess?sessionId=" + "{CHECKOUT_SESSION_ID}";
            var options = new SessionCreateOptions
            {
                Customer = stripeCustomerId,
                Mode = "payment",
                PaymentMethodTypes = new List<string> { "card" },
                LineItems = new List<SessionLineItemOptions>
                {
                    new SessionLineItemOptions { Price = priceId, Quantity = 1 }
                },
                SuccessUrl = successUrl,
                CancelUrl = $"{_clientUrl}/cancel",
            };

            // Cooling-off waiver evidence rides along as session metadata so it comes back on the
            // checkout.session.completed event and can be written onto the entitlement in the SAME
            // transaction as the grant. Only attached when the buyer actually consented — an absent key
            // is the honest "no waiver given", which the webhook treats as no waiver.
            if (waiverAccepted)
            {
                options.Metadata = new Dictionary<string, string>
                {
                    [CoolingOffPolicy.WaiverConsentMetadataKey] = "true",
                    [CoolingOffPolicy.WaiverVersionMetadataKey] = CoolingOffPolicy.CurrentWaiverVersion
                };
            }

            if (AppliesPlatformFee)
            {
                var grossApplicationFee = _applicationFeeWrapper.NettApplicationFee * 1.23m; // Polish VAT
                var price = await _stripeProductsService.GetPriceById(priceId);
                if (price != null && price.UnitAmount.HasValue)
                {
                    var applicationFeeAmount = (long)Math.Round(price.UnitAmount.Value * (double)grossApplicationFee);
                    options.PaymentIntentData = new SessionPaymentIntentDataOptions { ApplicationFeeAmount = applicationFeeAmount };
                }
            }

            var session = new SessionService().Create(options, requestOptions);
            return session.Url;
        }

        public async Task<bool> IsCheckoutPaidAsync(string sessionId)
        {
            StripeConfiguration.ApiKey = _stripeApiSecretKey;

            var service = new SessionService();
            Session session = await service.GetAsync(sessionId, requestOptions: BuildRequestOptions());

            return session.PaymentStatus.Equals("paid");
        }

        private static Dictionary<string, string>? LanguageMetadata(string? language)
            => string.IsNullOrWhiteSpace(language) ? null : new Dictionary<string, string> { [InvoiceLanguage.MetadataKey] = language };

        public string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null)
        {
            // Stripe rejects a trial_end in the past. Refuse before calling it, with the ids, so a bad
            // schedule is an explicit Error rather than a silently swallowed StripeException (KAN-175).
            if (trialEndUtc <= DateTime.UtcNow)
            {
                _logger.LogError($"Refusing to create the deferred subscription for customer {customerId}, price {priceId}: trial end {trialEndUtc:o} is not in the future.");
                return string.Empty;
            }

            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            var options = new SubscriptionCreateOptions
            {
                Customer = customerId,
                Items = new List<SubscriptionItemOptions>
                {
                    new SubscriptionItemOptions
                    {
                        Price = priceId
                    },
                },
                // The end of the period the buyer already paid for with the cooling-off order; the first
                // subscription charge falls exactly here.
                TrialEnd = trialEndUtc,
                Metadata = LanguageMetadata(language)
            };

            var service = new SubscriptionService();
            try
            {
                Subscription subscription = service.Create(options, requestOptions: BuildRequestOptions());
                return subscription.Id;
            }
            catch (StripeException ex)
            {
                // Every failure is logged now, not only the archived-price one: a failure here means the
                // buyer paid the first period but nothing will renew. Ids and Stripe's error code only.
                if (ex.Message.Contains("price specified is inactive"))
                    _logger.LogError($"An attempt has been made to create a subscription using an archived price (customer {customerId}, price {priceId}).");
                else
                    _logger.LogError($"Creating the deferred subscription failed for customer {customerId}, price {priceId}, trial end {trialEndUtc:o}: Stripe error type '{ex.StripeError?.Type}', code '{ex.StripeError?.Code}', HTTP {(int)ex.HttpStatusCode}, request {ex.StripeResponse?.RequestId}.");
                return string.Empty;
            }
        }

        public async Task<bool> RefundLatestPaymentAsync(string customerId)
        {
            var res = false;
            StripeConfiguration.ApiKey = _stripeApiSecretKey;

            try
            {
                // Retrieve the customer's latest payment intent
                var paymentIntentService = new PaymentIntentService();
                var paymentIntentListOptions = new PaymentIntentListOptions
                {
                    Customer = customerId,
                    Limit = 1
                };
                var paymentIntents = paymentIntentService.List(paymentIntentListOptions, BuildRequestOptions());
                var latestPaymentIntent = paymentIntents.FirstOrDefault();

                if (latestPaymentIntent != null)
                {
                    // Initiate a refund for the payment intent
                    var refundService = new RefundService();
                    var refundOptions = new RefundCreateOptions
                    {
                        PaymentIntent = latestPaymentIntent.Id
                    };
                    var refund = refundService.Create(refundOptions, BuildRequestOptions());

                    if (refund.Status.Equals("succeeded", StringComparison.InvariantCultureIgnoreCase))
                    {
                        res = true;
                    }
                }
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, $"StripeException occured while cancelling an order for subscription: {ex.Message}, {ex.StripeError}, {ex.HelpLink}, Status Code: {ex.HttpStatusCode}, {ex.StackTrace}, InnerException: {ex.InnerException}");
            }

            return res;
        }

        public async Task<bool> RefundPaymentAsync(string paymentReference)
        {
            if (string.IsNullOrWhiteSpace(paymentReference))
            {
                // A grant written without its PaymentReference cannot be reversed automatically. Refuse
                // loudly rather than falling back to "the latest payment", which would refund an
                // unrelated purchase.
                _logger.LogError("RefundPaymentAsync called with an empty payment reference; refusing to refund (no fallback to the customer's latest payment).");
                return false;
            }

            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            try
            {
                var refund = await new RefundService().CreateAsync(
                    new RefundCreateOptions { PaymentIntent = paymentReference }, BuildRequestOptions());

                if (refund == null)
                {
                    _logger.LogError($"Refund of payment {paymentReference} returned no refund object; treating as failed.");
                    return false;
                }

                // "pending" counts as ACCEPTED, unlike RefundLatestPaymentAsync's succeeded-only check.
                // Stripe settles card refunds synchronously ("succeeded") but some payment methods
                // return "pending" for a refund that is already irreversible on our side; reporting that
                // as a failure would leave the money returned AND the content still owned, and would
                // invite the buyer to retry into a double refund. "failed"/"canceled" stay failures.
                if (refund.Status.Equals("succeeded", StringComparison.InvariantCultureIgnoreCase))
                    return true;

                if (refund.Status.Equals("pending", StringComparison.InvariantCultureIgnoreCase))
                {
                    _logger.LogWarning($"Refund {refund.Id} of payment {paymentReference} is PENDING at the provider; treating it as accepted so access is revoked exactly once.");
                    return true;
                }

                _logger.LogError($"Refund {refund.Id} of payment {paymentReference} came back with status '{refund.Status}'; treating as failed.");
                return false;
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, $"StripeException while refunding payment {paymentReference}: {ex.Message}, {ex.StripeError}, Status Code: {ex.HttpStatusCode}, InnerException: {ex.InnerException}");
                return false;
            }
        }

        public async Task<bool> CancelSubscriptionsAsync(string customerId)
        {
            var res = false;
            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            try
            {
                var subscriptionService = new SubscriptionService();
                var subscriptionListOptions = new SubscriptionListOptions
                {
                    Customer = customerId,
                };
                var subscriptions = subscriptionService.List(subscriptionListOptions, requestOptions: BuildRequestOptions());
                var options = new SubscriptionCancelOptions { Prorate = false };
                foreach (var subscription in subscriptions)
                {
                    // CancelAsync returns the cancelled subscription on success and THROWS on failure (caught
                    // below), so reaching the next line means it worked. It used to log "failed" here on
                    // every successful cancel (KAN-175).
                    await subscriptionService.CancelAsync(subscription.Id, options, requestOptions: BuildRequestOptions());
                    _logger.LogInformation($"Subscription {subscription.Id} cancelled");
                }
                subscriptions = subscriptionService.List(subscriptionListOptions, requestOptions: BuildRequestOptions());
                if (subscriptions.Count() == 0) res = true;
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, $"StripeException occured while cancelling a subscription: {ex.Message}, {ex.StripeError}, {ex.HelpLink}, Status Code: {ex.HttpStatusCode}, {ex.StackTrace}, InnerException: {ex.InnerException}");
            }
            return res;
        }

        public async Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId)
        {
            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            var requestOptions = BuildRequestOptionsForEvent(eventAccountId);

            var paymentIntentService = new PaymentIntentService();
            var paymentIntent = paymentIntentService.Get(paymentReference, requestOptions: requestOptions);
            _logger.LogWarning($"Payment intent performed with an ID: {paymentIntent.Id}, methodId: {paymentIntent.PaymentMethodId}, and sourceId: {paymentIntent.SourceId}");
            var customerService = new CustomerService();
            var customerOptions = new CustomerUpdateOptions
            {
                InvoiceSettings = new CustomerInvoiceSettingsOptions()
                {
                    DefaultPaymentMethod = paymentIntent.PaymentMethodId
                }
            };
            Customer customer = customerService.Update(customerId, customerOptions, requestOptions: requestOptions);

            if (customer.StripeResponse.StatusCode == System.Net.HttpStatusCode.OK)
                _logger.LogInformation($"Default payment method set for customer {customerId}");
            else
                _logger.LogError($"Setting payment as default has not respond with 200 due to error {customer.StripeResponse.StatusCode}, requestId: {customer.StripeResponse.RequestId} with paymentIntent data. An ID: {paymentIntent.Id}, methodId: {paymentIntent.PaymentMethodId}, and sourceId: {paymentIntent.SourceId}");

            return new PaymentSettlement { AmountReceived = paymentIntent.AmountReceived, Currency = paymentIntent.Currency };
        }

        public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature)
        {
            var stripeEvent = EventUtility.ConstructEvent(rawJson, signature, _webhookSigningKey);
            return Project(stripeEvent);
        }

        // KAN-172: the mailbox verified the signature at the edge (or the event came straight from the Stripe
        // API during reconciliation), so this only parses. throwOnApiVersionMismatch: false on purpose — the
        // edge does not reject a version mismatch either, and the per-branch fail-loud guards still catch a
        // payload whose shape does not carry what a billing branch needs.
        public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson)
        {
            if (string.IsNullOrWhiteSpace(payloadJson))
                throw new ArgumentException("Empty Stripe event payload.", nameof(payloadJson));
            var stripeEvent = EventUtility.ParseEvent(payloadJson, throwOnApiVersionMismatch: false)
                ?? throw new ArgumentException("The payload is not a Stripe event.", nameof(payloadJson));
            if (string.IsNullOrWhiteSpace(stripeEvent.Type))
                throw new ArgumentException("The Stripe event carries no type.", nameof(payloadJson));
            return Project(stripeEvent);
        }

        /// <summary>
        /// The account the reconciliation job lists events for, stamped onto a listed event that carries no
        /// top-level account (Connect: the connected account; Standalone: none).
        /// </summary>
        protected virtual string? ReconciliationAccountId => null;

        public async Task<IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, IReadOnlyCollection<string> rawTypes, CancellationToken ct = default)
        {
            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            var options = new EventListOptions
            {
                Created = new DateRangeOptions { GreaterThanOrEqual = createdSinceUtc },
                Types = rawTypes.ToList(),
                Limit = 100
            };

            var result = new List<PaymentEventEnvelope>();
            await foreach (var stripeEvent in new EventService().ListAutoPagingAsync(options, BuildRequestOptions(), ct))
            {
                if (string.IsNullOrWhiteSpace(stripeEvent.Id)) continue;
                var raw = stripeEvent.RawJObject;
                if (raw != null && raw["account"] == null && ReconciliationAccountId != null)
                    raw["account"] = ReconciliationAccountId;
                result.Add(new PaymentEventEnvelope
                {
                    EventId = stripeEvent.Id,
                    RawType = stripeEvent.Type,
                    CreatedUtc = DateTime.SpecifyKind(stripeEvent.Created, DateTimeKind.Utc),
                    PayloadJson = raw?.ToString(Newtonsoft.Json.Formatting.None) ?? stripeEvent.ToJson()
                });
            }
            return result;
        }

        private PaymentWebhookEvent Project(Event stripeEvent)
        {
            // Null-safe throughout: a verified envelope with no data.object (or an object of an unexpected
            // shape) yields null fields, which the consumer's per-branch guards reject explicitly — never an NRE.
            var dataObject = stripeEvent.Data?.Object;
            var result = new PaymentWebhookEvent
            {
                RawType = stripeEvent.Type,
                EventId = stripeEvent.Id,
                AccountId = stripeEvent.Account
            };

            if (stripeEvent.Type == EventTypes.ProductCreated || stripeEvent.Type == EventTypes.ProductUpdated)
            {
                result.Type = PaymentEventType.ProductUpserted;
                var product = dataObject as Product;
                result.ProductId = product?.Id;
                result.ProductName = product?.Name;
                result.ProductDescription = product?.Description;
            }
            else if (stripeEvent.Type == EventTypes.ProductDeleted)
            {
                result.Type = PaymentEventType.ProductDeleted;
                var product = dataObject as Product;
                result.ProductId = product?.Id;
            }
            else if (stripeEvent.Type == EventTypes.AccountUpdated)
            {
                result.Type = PaymentEventType.ConnectAccountUpdated;
                var account = dataObject as Account;
                // For account.updated the connected account is the event subject; fall back to it
                // for filtering when the top-level Account is not populated.
                result.AccountId = stripeEvent.Account ?? account?.Id;
                result.ProductId = account?.Id;
            }
            else if (stripeEvent.Type == EventTypes.InvoicePaymentSucceeded)
            {
                result.Type = PaymentEventType.SubscriptionRenewed;
                var invoice = dataObject as Invoice;
                result.CustomerId = invoice?.CustomerId;
                result.Currency = invoice?.Currency;
                result.AmountPaid = invoice?.AmountPaid;
                if (invoice?.Parent?.SubscriptionDetails?.Metadata is { Count: > 0 } subscriptionMetadata)
                    result.Metadata = new Dictionary<string, string>(subscriptionMetadata);
                // dahlia relocated the subscription reference to invoice.parent.subscription_details;
                // the line still carries a SubscriptionId as a fallback. The consumer resolves the
                // authoritative period from this subscription (its item), NOT from the invoice line.
                result.SubscriptionId = invoice?.Parent?.SubscriptionDetails?.SubscriptionId
                    ?? invoice?.Lines?.Data?.FirstOrDefault()?.SubscriptionId;
                // Best-effort invoice-line period kept only as a last-resort fallback; may be null under
                // dahlia. The consumer prefers the subscription-item period (see SubscriptionRenewed).
                if (invoice != null && invoice.Lines?.Data?.Count > 0 && invoice.Lines.Data[0].Period != null)
                {
                    result.PeriodStart = invoice.Lines.Data[0].Period.Start;
                    result.PeriodEnd = invoice.Lines.Data[0].Period.End;
                }
            }
            // dahlia (2026-06-24) ALSO emits invoice_payment.paid (Data.Object is an InvoicePayment,
            // not an Invoice) and invoice.paid alongside invoice.payment_succeeded. They duplicate the
            // "paid" signal we already act on via SubscriptionRenewed. Classify as Ignored so they are a
            // clean no-op instead of a noisy "unexpected type" warning — and are never double-granted.
            else if (stripeEvent.Type == EventTypes.InvoicePaymentPaid || stripeEvent.Type == EventTypes.InvoicePaid)
            {
                result.Type = PaymentEventType.Ignored;
            }
            else if (stripeEvent.Type == EventTypes.CheckoutSessionCompleted)
            {
                result.Type = PaymentEventType.CheckoutCompleted;
                var session = dataObject as Session;
                result.SessionMode = session?.Mode;
                result.CustomerId = session?.CustomerId;
                result.Currency = session?.Currency;
                result.AmountTotal = session?.AmountTotal;
                result.PaymentReference = session?.PaymentIntentId;
                // Session metadata carries the cooling-off waiver evidence the SPA attached at checkout.
                if (session?.Metadata != null && session.Metadata.Count > 0)
                    result.Metadata = new Dictionary<string, string>(session.Metadata);
                // ⚠ BILLING-REVIEW: surface the line-item price id so the consumer can tell a one-time
                // content purchase (price mapped to a ContentPrice) from the cooling-off subscription
                // order (inline price_data, no persisted price id). Line items are not on the event, so
                // fetch them; a fetch failure leaves this null and the consumer treats it as cooling-off.
                if (session != null && string.Equals(session.Mode, "payment", StringComparison.Ordinal))
                {
                    try
                    {
                        StripeConfiguration.ApiKey = _stripeApiSecretKey;
                        var items = new SessionService().ListLineItems(session.Id,
                            new SessionLineItemListOptions { Limit = 1 }, BuildRequestOptionsForEvent(stripeEvent.Account));
                        result.LineItemPriceId = items.FirstOrDefault()?.Price?.Id;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, $"Failed to fetch checkout line items for session {session.Id}; one-time-content detection falls back to the cooling-off path.");
                    }
                }
            }
            else if (stripeEvent.Type == EventTypes.ChargeRefunded)
            {
                result.Type = PaymentEventType.PaymentRefunded;
                var charge = dataObject as Charge;
                result.CustomerId = charge?.CustomerId;
                // Only what the event carries (no Stripe read): the consumer tells a one-off purchase from a
                // subscription payment by the payment intent, and a full refund from a partial one by the flag.
                result.Currency = charge?.Currency;
                result.PaymentReference = charge?.PaymentIntentId;
                result.AmountTotal = charge?.Amount;
                result.AmountRefunded = charge?.AmountRefunded;
                result.Refunded = charge?.Refunded;
            }
            else
            {
                result.Type = PaymentEventType.Unknown;
                // Type and id only: the full event JSON (customer data included) is never logged (KAN-172).
                _logger.LogWarning($"Unexpected Stripe event type {stripeEvent.Type} (event {stripeEvent.Id}).");
            }

            return result;
        }
    }
}
