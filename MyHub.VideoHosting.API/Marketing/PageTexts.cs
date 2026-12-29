using System;
using System.Collections.Generic;
using System.Globalization;
using MyHub.VideoHosting.DTOs.Pages;

namespace MyHub.VideoHosting.API.Marketing
{
    /// <summary>
    /// The fixed words a section prints itself ("3 lekcje", "Darmowy podgląd"). One file for both renderers:
    /// <c>DTOs/Contract/page-texts.json</c>. Polish for an instance that starts in Polish, else English.
    /// </summary>
    public sealed class PageTexts
    {
        private static readonly Dictionary<string, PageTexts> All = Load();

        public string[] Lessons { get; set; } = Array.Empty<string>();
        public string[] Parts { get; set; } = Array.Empty<string>();
        public string Hours { get; set; } = "";
        public string Minutes { get; set; } = "";
        public string FreePreview { get; set; } = "";
        public string Free { get; set; } = "";
        public string Members { get; set; } = "";
        public string LibraryEmpty { get; set; } = "";
        public string RegularPrice { get; set; } = "";
        public string LowestPrice { get; set; } = "";
        public string MinPeople { get; set; } = "";
        public string Choose { get; set; } = "";
        public string FormInvalid { get; set; } = "";
        public string SendFailed { get; set; } = "";
        public string TooMany { get; set; } = "";
        public Dictionary<string, string> Errors { get; set; } = new();
        public string MailSubject { get; set; } = "";
        public string MailIntro { get; set; } = "";

        private bool _polish;

        public static PageTexts For(string? language) =>
            All[language?.StartsWith("pl", StringComparison.OrdinalIgnoreCase) == true ? "pl" : "en"];

        private static Dictionary<string, PageTexts> Load()
        {
            var all = ContractResource.Read<Dictionary<string, PageTexts>>("page-texts.json");
            all["pl"]._polish = true;
            return all;
        }

        public string LessonCount(int n) => Count(n, Lessons);
        public string PartCount(int n) => Count(n, Parts);

        /// <summary>"1 godz. 15 min", "50 min", "2 godz."</summary>
        public string Duration(int minutes)
        {
            var (h, m) = (minutes / 60, minutes % 60);
            return h == 0 ? $"{m} {Minutes}" : m == 0 ? $"{h} {Hours}" : $"{h} {Hours} {m} {Minutes}";
        }

        private string Count(int n, string[] forms)
        {
            var few = _polish && n % 10 is >= 2 and <= 4 && n % 100 is not (>= 12 and <= 14);
            return $"{n} {forms[n == 1 ? 0 : few ? 1 : 2]}";
        }
    }

    public static class PriceFormat
    {
        private const char NoBreakSpace = '\u00a0';

        /// <summary>
        /// Polish notation whatever the page language: "997 zł", "1440,50 USD", "12 997 zł". Written out rather than
        /// taken from pl-PL, whose grouping of four digits differs between .NET and the browser's Intl.
        /// </summary>
        public static string Format(decimal value, string currency)
        {
            var whole = decimal.Truncate(value);
            var digits = whole.ToString("0", CultureInfo.InvariantCulture);
            if (digits.Length > 4)
                for (var i = digits.Length - 3; i > 0; i -= 3) digits = digits.Insert(i, NoBreakSpace.ToString());
            if (value != whole) digits += "," + ((int)((value - whole) * 100)).ToString("00", CultureInfo.InvariantCulture);
            var symbol = currency switch { "PLN" => "zł", "EUR" => "€", _ => currency };
            return digits + NoBreakSpace + symbol;
        }
    }
}
