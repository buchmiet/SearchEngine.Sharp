
namespace SearchEngine.Snapshots;

// The sort texts of the documents of one segment, packed one after another into one char[]: text i is
// Chars[Starts[i] .. Starts[i + 1]). A segment of a million documents holds two arrays instead of a million strings,
// which a full collection would have to visit one by one (IndexSegment, Data layout).
//
// ── Cost ──
// 2 bytes per character and 4 bytes per document, and no object header per text; the segment copies the texts, so the
// caller's strings are not kept alive by the index.
//
// ── Thread safety ──
// Immutable after Build.
internal sealed class PackedTexts
{
    internal static readonly PackedTexts Empty = new([], [0]);

    private readonly char[] _chars;
    private readonly int[] _starts; // Count + 1 entries

    private PackedTexts(char[] chars, int[] starts)
    {
        _chars = chars;
        _starts = starts;
    }

    internal int Count => _starts.Length - 1;

    // The two arrays, for the snapshot writer (SnapshotWriter); not to be changed.
    internal char[] Chars => _chars;

    internal int[] Starts => _starts;

    // Wraps arrays that the caller has checked: starts has Count + 1 ascending entries from 0 to chars.Length
    // (SnapshotReader).
    internal static PackedTexts FromArrays(char[] chars, int[] starts) => new(chars, starts);

    internal ReadOnlySpan<char> this[int index]
        => _chars.AsSpan(_starts[index], _starts[index + 1] - _starts[index]);

    // Collects texts in order. With sizes known up front (a merge) the arrays of the result are filled in place. Without
    // (a build from entries) the texts collect in rented arrays that grow by doubling, and Build copies them once into
    // arrays of the exact size, so a one-document build allocates its two small arrays and nothing else.
    internal sealed class Builder
    {
        private readonly bool _rented;
        private char[] _chars;
        private int[] _starts;
        private int _count;
        private int _length;

        // The sizes are exact: Add must be called documents times with texts of chars characters in all.
        internal Builder(int documents, int chars)
        {
            _chars = chars == 0 ? [] : new char[chars];
            _starts = new int[documents + 1];
        }

        // The sizes are hints.
        internal Builder(int documentsHint)
        {
            _rented = true;
            _chars = Scratch.Rent<char>((int)Math.Clamp(documentsHint * 16L, 256, Array.MaxLength));
            _starts = Scratch.Rent<int>(Math.Max(4, documentsHint + 1));
            _starts[0] = 0; // rented arrays are not cleared
        }

        internal void Add(ReadOnlySpan<char> text)
        {
            if (_count + 1 >= _starts.Length)
                Grow(ref _starts, _starts.Length * 2, _count + 1);

            if (text.Length > _chars.Length - _length)
            {
                long needed = (long)_length + text.Length;
                if (needed > Array.MaxLength)
                    throw new InvalidOperationException("The sort texts of one segment are longer than one array can hold.");

                Grow(ref _chars, (int)Math.Min(Array.MaxLength, Math.Max(needed, _chars.Length * 2L)), _length);
            }

            text.CopyTo(_chars.AsSpan(_length));
            _length += text.Length;
            _starts[++_count] = _length;
        }

        // Only the rented mode grows; the exact mode has all its room from the start.
        private void Grow<T>(ref T[] array, int length, int used)
        {
            T[] larger = _rented ? Scratch.Rent<T>(length) : new T[length];
            array.AsSpan(0, used).CopyTo(larger);
            if (_rented)
                Scratch.Return(array);
            array = larger;
        }

        internal PackedTexts Build()
        {
            if (!_rented)
            {
                if (_chars.Length != _length || _starts.Length != _count + 1)
                    throw new InvalidOperationException("The texts do not fill the arrays that were sized for them.");
                return new(_chars, _starts);
            }

            var chars = _length == 0 ? [] : _chars.AsSpan(0, _length).ToArray();
            var starts = _starts.AsSpan(0, _count + 1).ToArray();
            Scratch.Return(_chars);
            Scratch.Return(_starts);
            return new(chars, starts);
        }
    }
}
