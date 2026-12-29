using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.API.Marketing
{
    /// <summary>Inquiries as CSV for a spreadsheet: UTF-8 with a byte order mark, one column per known field.</summary>
    public static class InquiryCsv
    {
        private static readonly string[] Fields = InquiryRules.Fields(new InquiryFormSection()).Select(f => f.Name).ToArray();

        public static byte[] Write(IEnumerable<InquiryDto> inquiries)
        {
            var csv = new StringBuilder();
            Row(csv, new[] { "createdUtc", "form" }.Concat(Fields));
            foreach (var i in inquiries)
                Row(csv, new[] { i.CreatedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), i.SectionId }
                    .Concat(Fields.Select(f => i.Values.TryGetValue(f, out var v) ? v : string.Empty)));
            return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        }

        private static void Row(StringBuilder csv, IEnumerable<string> cells) => csv.AppendJoin(',', cells.Select(Cell)).Append("\r\n");

        // Strangers type these values: a leading = + - @ would run as a formula when the owner opens the file.
        private static string Cell(string value)
        {
            if (value.Length > 0 && "=+-@\t\r".Contains(value[0])) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
