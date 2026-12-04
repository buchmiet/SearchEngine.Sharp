namespace SearchEngine.Snapshots;

// The size limits of an index and the checks that name them, so that a build or a change that exceeds one fails with
// a message instead of an overflow, a negative array length or an endless probe loop.
//
// ── Invariants ──
// Ordinals are ints. A query bitset has one bit per ordinal and QueryContext rounds its length up to a multiple of 64,
// so OrdinalCount stays at least 63 below int.MaxValue. A segment has an id table of 2^k int slots, at most half full
// (IdIndex), and no array is longer than Array.MaxLength, so a segment holds at most 2^29 documents. Posting and token
// character totals are summed as long and checked against Array.MaxLength before the arrays that hold them exist.
internal static class IndexLimits
{
    // The largest number of ordinals of one snapshot (dead and unused ordinals included).
    internal const int MaxOrdinals = int.MaxValue - 63;

    // The largest number of documents of one segment: IdIndex needs 2 * count slots, and 2^30 is the largest table.
    internal const int MaxDocumentsPerSegment = 1 << 29;

    // The first ordinal after a segment of length documents that starts at start: segments start on multiples of 64
    // (IndexSnapshot, Data layout).
    internal static long NextStart(long start, int length) => start + ((length + 63L) & ~63L);

    // Throws when a snapshot whose last segment ends at ordinal end (exclusive) would hold more ordinals than a query
    // bitset can address.
    internal static void CheckOrdinals(long end)
    {
        if (end > MaxOrdinals)
            throw new InvalidOperationException($"The index would need {end:N0} document ordinals; a snapshot has at most {MaxOrdinals:N0} (segments start on multiples of 64). Split the documents across several indexes.");
    }

    // Throws when one segment would hold more documents than it can address.
    internal static void CheckDocuments(long count)
    {
        if (count > MaxDocumentsPerSegment)
            throw new InvalidOperationException($"More than {MaxDocumentsPerSegment:N0} documents per index: {count:N0} documents in one segment. Split the documents across several indexes.");
    }

    // Throws when a flat array of count elements (what names the array, for the message) cannot exist.
    internal static int CheckArrayLength(long count, string what)
    {
        if (count > Array.MaxLength)
            throw new InvalidOperationException($"The index needs {count:N0} {what}, more than the {Array.MaxLength:N0} elements of the longest array. Split the documents across several indexes.");

        return (int)count;
    }
}
