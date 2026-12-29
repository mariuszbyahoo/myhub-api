using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    // The blocks of a stationary training page. Limits are in SectionRules.

    /// <summary>Short facts in one line, with dividers: duration, group size, price.</summary>
    public class FactsRowSection : Section
    {
        public List<Fact> Items { get; set; } = new();
    }

    public class Fact
    {
        public string? Label { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    public class CardGridSection : Section
    {
        public int Columns { get; set; } = 2;
        public List<Card> Cards { get; set; } = new();
    }

    public class Card
    {
        public string Heading { get; set; } = string.Empty;
        public List<string> Items { get; set; } = new();
        public string? Note { get; set; }
    }

    /// <summary>Prices that depend on distance or group size.</summary>
    public class PriceTiersSection : Section
    {
        public string? Heading { get; set; }
        public string? Note { get; set; }
        public List<PriceTier> Tiers { get; set; } = new();
    }

    public class PriceTier
    {
        public string Label { get; set; } = string.Empty;
        public int? MinPeople { get; set; }
        public decimal? Price { get; set; }
        public string Currency { get; set; } = "PLN";

        /// <summary>Text after the price, e.g. "od osoby + dojazd".</summary>
        public string? Suffix { get; set; }
    }

    /// <summary>A full-width dark band with one title.</summary>
    public class SectionBandSection : Section
    {
        public string Title { get; set; } = string.Empty;
    }
}
