using System.Numerics;

namespace SearchEngine.Index;

// Which form a posting list takes when a segment is packed (PostingList, Data layout). Auto is the only value that
// production code uses; the others force one form for every list with two or more ordinals (read by tests).
internal enum PostingEncoding
{
    Auto,
    Packed,
    Bitmap,
}

// Writes posting lists in the forms that PostingList reads. A pack does two passes over the lists: PlanList decides
// the form of each list and sizes the two arrays, Write fills them.
//
// ── Cost ──
// PlanList and Write each read every ordinal once. A list becomes a bitmap when the bitmap is at most BitmapBias
// times as large as the packed blocks and not larger than the ordinals as plain ints: adding a bitmap to a FastBitSet
// is a word-wise OR that takes a small fraction of the time of adding the same ordinals one by one (decoding a packed
// list costs about 1.2 ns per ordinal, an OR about 0.2 ns per word), so a list that dense is worth a few bytes more.
// The bound on the extra size is BitmapBias, and the lists it applies to are those with at least 3% of the documents.
internal static class PostingEncoder
{
    // Ordinals per block of a packed list.
    internal const int BlockSize = 64;

    // PostingBytes ends with this many zero bytes so that the 8-byte read of the last value stays inside the array.
    internal const int Padding = 8;

    internal const int BitmapBias = 4;

    // Where a list starts, as PostingList reads it, and how many bytes of PostingBytes and words of PostingBitmaps it
    // takes.
    internal readonly record struct Plan(int Start, int Bytes, int Words);

    // Decides the form of ordinals (ascending, no duplicates, not empty) and where it goes: byteOffset and wordOffset
    // are the sizes of the payload planned so far. Throws when the payload would not fit an array.
    internal static Plan PlanList(ReadOnlySpan<int> ordinals, PostingEncoding encoding, long byteOffset, long wordOffset)
    {
        if (ordinals.Length == 1)
            return new(ordinals[0], 0, 0);

        int bitmapWords = (ordinals[^1] >> 6) - (ordinals[0] >> 6) + 1;
        long bitmapBytes = 8L * (1 + bitmapWords);
        int packedBytes = PackedSize(ordinals);
        bool bitmap = encoding switch
        {
            PostingEncoding.Packed => false,
            PostingEncoding.Bitmap => true,
            _ => bitmapBytes <= (long)packedBytes * BitmapBias && bitmapBytes <= 4L * ordinals.Length,
        };

        if (bitmap)
        {
            if (wordOffset + 1 + bitmapWords > Array.MaxLength)
                throw new InvalidOperationException("The postings of the segment are too large to pack.");

            return new(~(int)wordOffset, 0, 1 + bitmapWords);
        }

        if (byteOffset + packedBytes + Padding > Array.MaxLength)
            throw new InvalidOperationException("The postings of the segment are too large to pack.");

        return new((int)byteOffset, packedBytes, 0);
    }

    // Writes ordinals in the form that PlanList chose, which start tells. The arrays are zero-filled and sized by the
    // plans.
    internal static void Write(ReadOnlySpan<int> ordinals, int start, byte[] bytes, ulong[] bitmaps)
    {
        if (ordinals.Length == 1)
            return;

        if (start >= 0)
        {
            WritePacked(ordinals, bytes.AsSpan(start));
            return;
        }

        int firstWord = ordinals[0] >> 6;
        int wordCount = (ordinals[^1] >> 6) - firstWord + 1;
        var words = bitmaps.AsSpan(~start, 1 + wordCount);
        words[0] = (uint)firstWord | (ulong)wordCount << 32;
        foreach (int ordinal in ordinals)
            words[1 + (ordinal >> 6) - firstWord] |= 1UL << (ordinal & 63);
    }

    // The width in bits of the largest gap of the block that starts at ordinals[start]; previous is the ordinal before
    // it (-1 for the first block).
    private static int BlockWidth(ReadOnlySpan<int> ordinals, int start, int previous)
    {
        uint max = 0;
        int end = Math.Min(ordinals.Length, start + BlockSize);
        for (int i = start; i < end; i++)
        {
            max |= (uint)(ordinals[i] - previous - 1);
            previous = ordinals[i];
        }

        return 32 - BitOperations.LeadingZeroCount(max);
    }

    private static int PackedSize(ReadOnlySpan<int> ordinals)
    {
        int size = 0;
        for (int start = 0; start < ordinals.Length; start += BlockSize)
        {
            int n = Math.Min(BlockSize, ordinals.Length - start);
            int width = BlockWidth(ordinals, start, start == 0 ? -1 : ordinals[start - 1]);
            size += 1 + (n * width + 7) / 8;
        }

        return size;
    }

    private static void WritePacked(ReadOnlySpan<int> ordinals, Span<byte> destination)
    {
        int position = 0;
        for (int start = 0; start < ordinals.Length; start += BlockSize)
        {
            int previous = start == 0 ? -1 : ordinals[start - 1];
            int width = BlockWidth(ordinals, start, previous);
            int n = Math.Min(BlockSize, ordinals.Length - start);
            destination[position++] = (byte)width;

            // Value i takes bits [i * width, (i + 1) * width) of the block, low bits first: the values pass through
            // a bit accumulator that is written out a byte at a time, so every byte of the block is written.
            ulong accumulator = 0;
            int accumulated = 0;
            for (int i = 0; i < n; i++)
            {
                accumulator |= (ulong)(uint)(ordinals[start + i] - previous - 1) << accumulated;
                previous = ordinals[start + i];
                accumulated += width;
                while (accumulated >= 8)
                {
                    destination[position++] = (byte)accumulator;
                    accumulator >>= 8;
                    accumulated -= 8;
                }
            }

            if (accumulated > 0)
                destination[position++] = (byte)accumulator;
        }
    }
}
