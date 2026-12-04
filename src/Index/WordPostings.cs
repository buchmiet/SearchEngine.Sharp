namespace SearchEngine.Index;

// Offset and count of a token's postings, as in IndexSegment.PostingOffsets and PostingCounts (PostingList, Data layout).
internal readonly struct WordPostings(int offset, int count)
{
    public int Offset { get; } = offset;
    public int Count { get; } = count;
}
