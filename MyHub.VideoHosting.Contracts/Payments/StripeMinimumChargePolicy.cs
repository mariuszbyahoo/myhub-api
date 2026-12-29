using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// Stripe's per-currency MINIMUM charge amount, in ONE place, so a sub-minimum content price is
    /// refused when the creator saves it instead of succeeding locally and then 400ing at checkout with
    /// a raw provider string ("total amount due must add up to at least 2.00 zl PLN"). That failure mode
    /// is what KAN-69 was originally reported as: the price saved fine, the Stripe price object was
    /// created fine, and only the BUYER ever met the error.
    /// <para>
    /// Pure functions over (amount, currency) — no HTTP, no DB — so the two admin services, the raw
    /// price endpoint and the tests all quote one source rather than four re-implementations that drift.
    /// Same shape as WebAnalyticsPolicy and CoolingOffPolicy.
    /// </para>
    /// <para>
    /// Source: Stripe "Supported currencies" -> "Minimum and maximum charge amounts",
    /// https://docs.stripe.com/currencies#minimum-and-maximum-charge-amounts (verified 2026-08-09).
    /// </para>
    /// </summary>
    public static class StripeMinimumChargePolicy
    {
        /// <summary>Machine-readable 400 code for an amount below Stripe's minimum for its currency. The
        /// admin SPA surfaces <c>body.code</c>, so this string is a CONTRACT — renaming it silently turns
        /// a specific field error into a generic failure in the panel. Kebab-case, matching the newer
        /// admin convention (AdminAnnouncementsController, WebAnalyticsPolicy).</summary>
        public const string BelowMinimumCode = "price-below-stripe-minimum";

        /// <summary>
        /// A currency's minimum: the amount in the currency's MINOR unit (what the Stripe API and our
        /// OneTimePriceInfo.Amount both carry), plus the display spelling for the operator-facing message.
        /// <para>
        /// The two are stored side by side rather than derived from each other on purpose: the minor-unit
        /// conversion is not uniform. Stripe writes "50 JPY" and "10 MXN", but JPY is a ZERO-decimal
        /// currency (50 minor units) while MXN is two-decimal (1000 minor units). Deriving one from the
        /// other would need a second zero-decimal table to stay right, so both numbers are written out and
        /// can be checked against the doc by eye.
        /// </para>
        /// </summary>
        public readonly struct Minimum
        {
            /// <summary>The floor in the currency's minor unit — directly comparable to a price amount.</summary>
            public long MinorUnits { get; }

            /// <summary>How the doc spells it, e.g. "2.00 PLN" or "50 JPY". For humans only.</summary>
            public string Display { get; }

            public Minimum(long minorUnits, string display)
            {
                MinorUnits = minorUnits;
                Display = display;
            }
        }

        // Stripe's published table, transcribed whole. Adding or correcting a currency is one line.
        //
        // Left column = the doc's figure; right = the same figure in minor units. Two-decimal unless the
        // comment says otherwise (JPY and KRW are the only zero-decimal entries in Stripe's minimum list).
        private static readonly IReadOnlyDictionary<string, Minimum> Minimums =
            new Dictionary<string, Minimum>(StringComparer.OrdinalIgnoreCase)
            {
                ["usd"] = new(50, "0.50 USD"),
                ["aed"] = new(200, "2.00 AED"),
                ["ars"] = new(50, "0.50 ARS"),
                ["aud"] = new(50, "0.50 AUD"),
                ["brl"] = new(50, "0.50 BRL"),
                ["cad"] = new(50, "0.50 CAD"),
                ["chf"] = new(50, "0.50 CHF"),
                ["cop"] = new(50, "0.50 COP"),
                ["czk"] = new(1500, "15.00 CZK"),
                ["dkk"] = new(250, "2.50 DKK"),
                ["eur"] = new(50, "0.50 EUR"),
                ["gbp"] = new(30, "0.30 GBP"),
                ["hkd"] = new(400, "4.00 HKD"),
                ["huf"] = new(17500, "175.00 HUF"), // two-decimal for CHARGES (zero-decimal only for payouts)
                ["idr"] = new(50, "0.50 IDR"),
                ["ils"] = new(50, "0.50 ILS"),
                ["inr"] = new(50, "0.50 INR"),
                ["jpy"] = new(50, "50 JPY"),        // zero-decimal: 50 yen IS 50 minor units
                ["krw"] = new(50, "50 KRW"),        // zero-decimal
                ["mxn"] = new(1000, "10 MXN"),      // two-decimal: 10 pesos = 1000 centavos
                ["myr"] = new(200, "2.00 MYR"),
                ["nok"] = new(300, "3.00 NOK"),
                ["nzd"] = new(50, "0.50 NZD"),
                ["php"] = new(50, "0.50 PHP"),
                ["pln"] = new(200, "2.00 PLN"),     // the currency MyHub actually sells in today
                ["ron"] = new(200, "2.00 RON"),
                ["rub"] = new(50, "0.50 RUB"),
                ["sek"] = new(300, "3.00 SEK"),
                ["sgd"] = new(50, "0.50 SGD"),
                ["thb"] = new(1000, "10 THB"),      // two-decimal: 10 baht = 1000 satang
                ["zar"] = new(50, "0.50 ZAR"),
            };

        /// <summary>
        /// Stripe's minimum for <paramref name="currency"/> (ISO 4217, case-insensitive), or null when the
        /// currency is not in the table.
        /// </summary>
        public static Minimum? MinimumFor(string? currency) =>
            !string.IsNullOrWhiteSpace(currency) && Minimums.TryGetValue(currency.Trim(), out var min)
                ? min
                : null;

        /// <summary>
        /// True when <paramref name="amountMinorUnits"/> is below Stripe's minimum for
        /// <paramref name="currency"/> — i.e. this price would be accepted here and then rejected at
        /// checkout.
        /// <para>
        /// FAIL-OPEN on an unknown currency: a currency absent from the table returns false and saves as
        /// before. This is hardening for a known failure, not a currency allow-list, and a stale table
        /// blocking a legitimate save would be a worse regression than the bug being fixed. An unlisted
        /// currency is no worse off than today — Stripe still enforces its own floor at checkout. The
        /// three-letter shape is separately checked where the raw endpoint already checked it.
        /// </para>
        /// </summary>
        public static bool IsBelowMinimum(long amountMinorUnits, string? currency)
        {
            var min = MinimumFor(currency);
            return min.HasValue && amountMinorUnits < min.Value.MinorUnits;
        }

        /// <summary>
        /// The operator-facing half of the refusal: names the currency's floor so the admin knows what to
        /// type next, rather than just being told "no". Pairs with <see cref="BelowMinimumCode"/>, which is
        /// what the SPA branches on.
        /// </summary>
        public static string DescribeMinimum(string? currency)
        {
            var min = MinimumFor(currency);
            return min.HasValue
                ? $"Stripe will not charge less than {min.Value.Display}, so a price below that cannot be sold. Raise the price to at least {min.Value.Display}."
                : "The price is below the minimum Stripe will charge for this currency.";
        }
    }
}
