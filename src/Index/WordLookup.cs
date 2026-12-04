namespace SearchEngine.Index;

// Token text → (offset, count) of its postings in IndexSegment.PostingDocIds, for one segment. The token arrays are
// sorted by length, so they cannot be searched by text; this open-addressing table finds a token by hashing the text
// and comparing it with the slice of IndexSegment.WordsArray that the candidate names. No token is a string object:
// a segment with a million tokens adds a few arrays to the heap, not a million objects that every full collection
// would have to mark (IndexSegment, Data layout).
//
// ── Data layout ──
// A slot is one long: the hash of the token in the high 32 bits and its token index + 1 in the low 32 bits; 0 is an
// empty slot. The table has at least twice as many slots as tokens (a power of two) and resolves collisions by linear
// probing. A lookup compares hashes first and reads the token only when they are equal, so a probe past another
// token touches no token text.
//
// ── Thread safety ──
// Immutable after construction.
internal sealed class WordLookup
{
    private readonly long[] _slots;
    private readonly int _mask;
    private readonly char[] _wordsArray;
    private readonly int[] _wordEnds;
    private readonly int[] _wordLengths;
    private readonly int[] _postingOffsets;
    private readonly int[] _postingCounts;

    internal WordLookup(char[] wordsArray, int[] wordEnds, int[] wordLengths, int[] postingOffsets, int[] postingCounts)
    {
        _wordsArray = wordsArray;
        _wordEnds = wordEnds;
        _wordLengths = wordLengths;
        _postingOffsets = postingOffsets;
        _postingCounts = postingCounts;

        int capacity = 4;
        while (capacity < wordLengths.Length * 2)
            capacity <<= 1;

        _slots = new long[capacity];
        _mask = capacity - 1;
        for (int i = 0; i < wordLengths.Length; i++)
        {
            var word = WordAt(i);
            int hash = Hash(word);
            int slot = hash & _mask;
            while (_slots[slot] != 0)
            {
                // A probe passes another token only when the slot is taken; the text is compared only when the hashes
                // are equal.
                long entry = _slots[slot];
                if ((int)(entry >> 32) == hash && !HasDuplicate && WordAt((int)entry - 1).SequenceEqual(word))
                    HasDuplicate = true;

                slot = (slot + 1) & _mask;
            }

            _slots[slot] = Pack(hash, i);
        }
    }

    // True when two tokens have the same text, which a segment never has; a lookup then finds only the first of them
    // (read by the snapshot reader, which rejects such a file).
    internal bool HasDuplicate { get; private set; }

    // The number of tokens.
    internal int Count => _wordLengths.Length;

    // string.GetHashCode is randomized per process, so a caller cannot choose tokens that collide.
    internal static int Hash(ReadOnlySpan<char> word) => string.GetHashCode(word);

    // The token index of word, or -1.
    internal int IndexOf(ReadOnlySpan<char> word)
    {
        int hash = Hash(word);
        int slot = hash & _mask;
        while (true)
        {
            long entry = _slots[slot];
            if (entry == 0)
                return -1;

            if ((int)(entry >> 32) == hash)
            {
                int index = (int)entry - 1;
                if (_wordLengths[index] == word.Length && WordAt(index).SequenceEqual(word))
                    return index;
            }

            slot = (slot + 1) & _mask;
        }
    }

    internal bool TryGetValue(ReadOnlySpan<char> word, out WordPostings postings)
    {
        int index = IndexOf(word);
        if (index < 0)
        {
            postings = default;
            return false;
        }

        postings = new(_postingOffsets[index], _postingCounts[index]);
        return true;
    }

    internal bool ContainsKey(ReadOnlySpan<char> word) => IndexOf(word) >= 0;

    // Throws KeyNotFoundException for a token that is not indexed.
    internal WordPostings this[ReadOnlySpan<char> word]
        => TryGetValue(word, out var postings) ? postings : throw new KeyNotFoundException();

    private ReadOnlySpan<char> WordAt(int index)
        => _wordsArray.AsSpan(_wordEnds[index] - _wordLengths[index], _wordLengths[index]);

    private static long Pack(int hash, int index) => ((long)hash << 32) | (uint)(index + 1);
}
