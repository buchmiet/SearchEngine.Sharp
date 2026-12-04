using System.Runtime.InteropServices;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SearchEngine.Index;

// The documents that contain one token of one segment, as local ordinals in ascending order, read from the packed
// posting storage of IndexSegment without copying or allocating.
//
// ── Data layout ──
// A list is stored in one of three forms, chosen per token by PostingEncoder when the segment is packed. The form is
// told by the pair (start, count) that IndexSegment keeps per token (PostingOffsets, PostingCounts):
//
//   count == 1     the only ordinal is start itself; the list has no payload
//   start >= 0     packed blocks in PostingBytes at start (below)
//   start < 0      bitmap: PostingBitmaps[~start] is a header, its low 32 bits the first word index and its high 32
//                  bits the number of words, followed by those words. Ordinal i is bit (i & 63) of word i >> 6. The
//                  words outside the stored range are zero.
//
// Packed blocks: the gaps between neighbours are stored, gap = ordinal - previous ordinal - 1 with -1 before the
// first, so a run of adjacent documents has gaps of 0. The gaps come in blocks of PostingEncoder.BlockSize (the last
// block may be shorter). A block is one byte w, the width in bits of its largest gap, then its n gaps of w bits each,
// back to back, low bits first, in ceil(n * w / 8) bytes. A decoder reads each gap with one 8-byte load at the byte
// that holds its first bit, which is why PostingBytes ends with PostingEncoder.Padding zero bytes. Every gap
// is decoded the same way, with no branch that depends on the data, unlike a variable-length integer.
//
// The bitmap form is chosen for the dense lists (PostingEncoder, Cost): AddTo then ORs words, which a segment aligns to
// the words of the result (IndexSnapshot, Data layout).
internal readonly struct PostingList
{
    private readonly byte[]? _bytes;
    private readonly ulong[]? _bitmaps;
    private readonly int _start;
    private readonly int _count;

    internal PostingList(byte[] bytes, ulong[] bitmaps, int start, int count)
    {
        _bytes = bytes;
        _bitmaps = bitmaps;
        _start = start;
        _count = count;
    }

    // Number of documents in the list; O(1).
    internal int Count => _count;

    // True when the list holds one document, and then its ordinal.
    internal bool TryGetSingle(out int ordinal)
    {
        ordinal = _start;
        return _count == 1;
    }

    // Adds offset + ordinal for every ordinal: the offset of a segment is a multiple of 64, so a bitmap list is OR-ed
    // word by word; any other offset takes the bit-by-bit path.
    internal void AddTo(FastBitSet set, int offset)
    {
        if (_count == 0)
            return;

        if (_count == 1)
        {
            set.Add(offset + _start);
            return;
        }

        if (_start < 0)
        {
            var bitmap = _bitmaps!.AsSpan(~_start);
            ulong header = bitmap[0];
            int firstWord = (int)(uint)header;
            int wordCount = (int)(header >> 32);
            if ((offset & 63) == 0)
            {
                set.OrWords((offset >> 6) + firstWord, bitmap.Slice(1, wordCount));
                return;
            }

            for (int w = 0; w < wordCount; w++)
            {
                ulong bits = bitmap[1 + w];
                int baseOrdinal = offset + ((firstWord + w) << 6);
                while (bits != 0)
                {
                    set.Add(baseOrdinal + BitOperations.TrailingZeroCount(bits));
                    bits &= bits - 1;
                }
            }

            return;
        }

        var bytes = _bytes!;
        var words = set.Words;
        int position = _start;
        int ordinal = offset - 1;
        for (int remaining = _count; remaining > 0; remaining -= PostingEncoder.BlockSize)
        {
            int n = Math.Min(PostingEncoder.BlockSize, remaining);
            int width = bytes[position++];
            ulong mask = (1UL << width) - 1;
            if (width == 0)
            {
                // n adjacent documents.
                set.AddRange(ordinal + 1, n);
                ordinal += n;
                continue;
            }

            // One check per block lets the loop read without one per value: the last read of the block ends 7 bytes
            // after the block, and PostingBytes holds Padding bytes after the last block.
            int blockBytes = (n * width + 7) >> 3;
            if ((uint)(position + blockBytes + 7) > (uint)bytes.Length)
                throw new InvalidOperationException("A packed posting list runs past the end of PostingBytes.");

            ref byte origin = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bytes), position);
            int bit = 0;
            for (int i = 0; i < n; i++)
            {
                ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, bit >> 3));
                ordinal += (int)((word >> (bit & 7)) & mask) + 1;
                words[ordinal >> 6] |= 1UL << ordinal;
                bit += width;
            }

            position += blockBytes;
        }
    }

    // Writes map[ordinal] for the first destination.Length ordinals, in order: the record ids of the first documents,
    // without a buffer of ordinals in between. destination.Length must not exceed Count.
    internal void CopyMapped(int[] map, Span<int> destination)
    {
        if (destination.IsEmpty)
            return;

        if (_count == 1)
        {
            destination[0] = map[_start];
            return;
        }

        if (_start < 0)
        {
            var bitmap = _bitmaps!;
            int index = ~_start;
            ulong header = bitmap[index++];
            int baseOrdinal = (int)(uint)header << 6;
            int written = 0;
            while (written < destination.Length)
            {
                for (ulong bits = bitmap[index++]; bits != 0 && written < destination.Length; bits &= bits - 1)
                    destination[written++] = map[baseOrdinal + BitOperations.TrailingZeroCount(bits)];
                baseOrdinal += 64;
            }

            return;
        }

        var bytes = _bytes!;
        int position = _start;
        int ordinal = -1;
        for (int done = 0; done < destination.Length;)
        {
            int n = Math.Min(Math.Min(PostingEncoder.BlockSize, _count - done), destination.Length - done);
            int width = bytes[position++];
            ulong mask = (1UL << width) - 1;
            int blockBytes = (Math.Min(PostingEncoder.BlockSize, _count - done) * width + 7) >> 3;
            if ((uint)(position + blockBytes + 7) > (uint)bytes.Length)
                throw new InvalidOperationException("A packed posting list runs past the end of PostingBytes.");

            ref byte origin = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bytes), position);
            var block = destination.Slice(done, n);
            int bit = 0;
            for (int i = 0; i < block.Length; i++)
            {
                ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, bit >> 3));
                ordinal += (int)((word >> (bit & 7)) & mask) + 1;
                block[i] = map[ordinal];
                bit += width;
            }

            position += blockBytes;
            done += n;
        }
    }

    public Enumerator GetEnumerator() => new(new Reader(this));

    // Decodes a list in steps, many ordinals at a time.
    internal struct Reader
    {
        private const int Packed = 0;
        private const int Bitmap = 1;
        private const int Single = 2;

        private readonly byte[]? _bytes;
        private readonly ulong[]? _bitmaps;
        private readonly int _kind;
        private readonly int _wordEnd; // bitmap: index after the last word in _bitmaps
        private int _position; // packed: next byte; bitmap: index of the current word in _bitmaps; single: the ordinal
        private int _remaining; // packed and single: ordinals not yet read
        private int _previous; // packed: the last ordinal read; bitmap: ordinal of bit 0 of the current word
        private ulong _bits; // bitmap: the bits of the current word not yet read

        internal Reader(PostingList list)
        {
            _bytes = list._bytes;
            _bitmaps = list._bitmaps;
            if (list._count == 1)
            {
                _kind = Single;
                _remaining = 1;
                _position = list._start;
            }
            else if (list._count > 1 && list._start < 0)
            {
                ulong header = list._bitmaps![~list._start];
                _kind = Bitmap;
                _previous = (int)(uint)header << 6;
                _position = ~list._start + 1;
                _wordEnd = _position + (int)(header >> 32);
                _bits = list._bitmaps[_position];
            }
            else
            {
                _kind = Packed;
                _remaining = list._count;
                _position = list._start;
                _previous = -1;
            }
        }

        // Reads the next ordinals into destination, which holds at least PostingEncoder.BlockSize, and returns how
        // many; 0 at the end.
        internal int Read(Span<int> destination)
        {
            switch (_kind)
            {
                case Packed:
                    return ReadPackedBlock(destination);

                case Bitmap:
                    return ReadBitmap(destination);

                default:
                    if (_remaining == 0)
                        return 0;

                    _remaining = 0;
                    destination[0] = _position;
                    return 1;
            }
        }

        private int ReadBitmap(Span<int> destination)
        {
            var words = _bitmaps!;
            ulong bits = _bits;
            int position = _position;
            int baseOrdinal = _previous;
            int written = 0;
            while (true)
            {
                while (bits != 0)
                {
                    if (written == destination.Length)
                        goto Full;

                    destination[written++] = baseOrdinal + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                }

                if (++position >= _wordEnd)
                    break;

                bits = words[position];
                baseOrdinal += 64;
            }

        Full:
            _bits = bits;
            _position = position;
            _previous = baseOrdinal;
            return written;
        }

        private int ReadPackedBlock(Span<int> destination)
        {
            if (_remaining == 0)
                return 0;

            var bytes = _bytes!;
            int n = Math.Min(PostingEncoder.BlockSize, _remaining);
            destination = destination[..n];
            int width = bytes[_position++];
            ulong mask = (1UL << width) - 1;
            int blockBytes = (n * width + 7) >> 3;
            if ((uint)(_position + blockBytes + 7) > (uint)bytes.Length)
                throw new InvalidOperationException("A packed posting list runs past the end of PostingBytes.");

            ref byte origin = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bytes), _position);
            int ordinal = _previous;
            int bit = 0;
            for (int i = 0; i < destination.Length; i++)
            {
                ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, bit >> 3));
                ordinal += (int)((word >> (bit & 7)) & mask) + 1;
                destination[i] = ordinal;
                bit += width;
            }

            _previous = ordinal;
            _position += blockBytes;
            _remaining -= n;
            return n;
        }
    }

    // The ordinals in ascending order, read a block at a time.
    internal struct Enumerator
    {
        [InlineArray(PostingEncoder.BlockSize)]
        private struct Block
        {
            private int _first;
        }

        private Reader _reader;
        private Block _block;
        private int _index;
        private int _filled;

        internal Enumerator(Reader reader) => _reader = reader;

        public int Current { get; private set; }

        public bool MoveNext()
        {
            if (_index == _filled)
            {
                _filled = _reader.Read(_block);
                _index = 0;
                if (_filled == 0)
                    return false;
            }

            Current = _block[_index++];
            return true;
        }
    }
}
