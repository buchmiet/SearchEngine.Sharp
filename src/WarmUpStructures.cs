using SearchEngine.Snapshots;

namespace SearchEngine;

/// <summary>
/// The lookup structures of an index that are built on first use and that a warm-up can build ahead of the first
/// query.
/// </summary>
/// <remarks>See <see cref="IndexUpdaterOptions.WarmUp"/> and <see cref="IndexSnapshot.WarmUp(WarmUpStructures)"/>.</remarks>
[Flags]
public enum WarmUpStructures
{
    /// <summary>No structure.</summary>
    None = 0,

    /// <summary>The substring index that <see cref="WordMatchMethod.Within"/> terms of two or more characters use.</summary>
    WithinIndex = 1,

    /// <summary>The token order that globs with a literal prefix, such as <c>report-2024-*</c>, use. Segments with
    /// fewer than 256 tokens never need it and are skipped.</summary>
    PrefixOrder = 2,

    /// <summary>The order of the largest segment that <see cref="SearchSortMode.NaturalSortAscending"/> walks for queries with many hits.</summary>
    NaturalSort = 4,

    /// <summary>Every structure.</summary>
    All = WithinIndex | PrefixOrder | NaturalSort,
}
