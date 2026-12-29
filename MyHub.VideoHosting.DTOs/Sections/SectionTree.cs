using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>A document is a list of sections, and a <c>columns</c> section holds more. Anything that has to find a
    /// section wherever it sits (anchors, forms, limits) walks it with this.</summary>
    public static class SectionTree
    {
        /// <summary>Every section, depth first: a columns section, then the blocks of its columns in order.</summary>
        public static IEnumerable<Section> Flatten(IEnumerable<Section> sections)
        {
            foreach (var s in sections)
            {
                if (s == null) continue;
                yield return s;
                if (s is ColumnsSection c)
                    foreach (var column in c.Columns ?? new())
                        foreach (var inner in Flatten(column?.Blocks ?? new())) yield return inner;
            }
        }
    }
}
