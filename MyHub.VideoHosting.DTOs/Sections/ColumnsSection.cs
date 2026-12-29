using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    public enum ColumnsGap { Small, Normal, Large }

    public enum ColumnsVerticalAlign { Top, Center, Bottom }

    /// <summary>Below the breakpoint the columns stack: in document order, or the last column first.</summary>
    public enum ColumnsMobile { Stack, StackReversed }

    /// <summary>
    /// A layout container: 2 or 3 columns, each an ordered list of any section except another <c>columns</c> (one level of
    /// nesting). The ratio is a preset: "1:1", "3:2", "2:3" (two columns) or "1:1:1" (three).
    /// </summary>
    public class ColumnsSection : Section
    {
        public const string Ratio11 = "1:1", Ratio32 = "3:2", Ratio23 = "2:3", Ratio111 = "1:1:1";
        public static readonly string[] Ratios = { Ratio11, Ratio32, Ratio23, Ratio111 };

        public string Ratio { get; set; } = Ratio11;

        [JsonConverter(typeof(CamelCaseEnumConverter))]
        public ColumnsGap Gap { get; set; } = ColumnsGap.Normal;

        [JsonConverter(typeof(CamelCaseEnumConverter))]
        public ColumnsVerticalAlign VerticalAlign { get; set; } = ColumnsVerticalAlign.Top;

        [JsonConverter(typeof(CamelCaseEnumConverter))]
        public ColumnsMobile Mobile { get; set; } = ColumnsMobile.Stack;

        public List<SectionColumn> Columns { get; set; } = new();

        /// <summary>The number of columns a ratio preset has, or 0 for anything else.</summary>
        public static int CountFor(string? ratio) => ratio switch { Ratio11 or Ratio32 or Ratio23 => 2, Ratio111 => 3, _ => 0 };
    }

    public class SectionColumn
    {
        public List<Section> Blocks { get; set; } = new();
    }
}
