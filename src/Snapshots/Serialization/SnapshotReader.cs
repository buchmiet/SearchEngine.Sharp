using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SearchEngine.Index;

namespace SearchEngine.Snapshots;

// Reads a snapshot file (SnapshotFormat, Data layout) into an IndexSnapshot, checking everything it reads.
//
// ── Invariants ──
// A snapshot that comes out has the invariants of one that IndexSnapshotBuilder or IndexUpdater built, and each is
// checked here, because the query code reads the arrays without checking them:
//   - every section has the tag, the length and the checksum that its place in the file requires;
//   - tokens are non-empty, sorted by descending length and distinct; the posting list of each token lies where the
//     previous one ended, holds count ordinals ascending and below the document count in the form its start says
//     (PostingList, Data layout), and the two payload arrays are exactly filled;
//   - the sort texts start at 0, ascend and end at the length of the character array;
//   - record ids are unique within a segment and a live id occurs in one segment only (IndexUpdater, Invariants);
//   - a dead set has as many bits as its header says, all below the document count, and leaves a live document;
//   - the segments fit the ordinals of a snapshot (IndexLimits), and the tokenization flags are known.
// What the file cannot prove is that the posting lists belong to the documents' texts: the original texts are not in
// it. The checksums detect damage, not a file written to match.
//
// ── Cost ──
// Time: one pass over every array, a decode of every posting list, and the builds of the token lookup table and the id
// table of each segment (the updater needs the id table anyway). Memory: each array is allocated once, at its final
// size, and read in chunks through one rented buffer. A stream that cannot tell how much is left (not seekable) gives
// no bound on a declared length, so an array larger than FirstGrowthBytes starts at that size and doubles as data
// arrives: a file that lies about a length costs memory in proportion to the bytes it really holds, and a valid file
// costs up to twice the array transiently.
internal static class SnapshotReader
{
    internal static async ValueTask<IndexSnapshot> ReadAsync<TIo>(Stream stream, CancellationToken cancellationToken)
        where TIo : ISnapshotIo
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("Snapshot files are little-endian and can be written and read only on a little-endian processor.");

        var buffer = ArrayPool<byte>.Shared.Rent(SnapshotFormat.ChunkBytes);
        try
        {
            var reader = new SectionReader<TIo>(stream, buffer, cancellationToken);
            await reader.ReadHeaderAsync().ConfigureAwait(false);
            var meta = ParseMeta(await reader.ReadSmallAsync(SnapshotFormat.Meta).ConfigureAwait(false));
            reader.RequireAvailable((long)meta.SegmentCount * MinSegmentBytes + SnapshotFormat.SectionFrameBytes + 8, "the segments");

            var segments = new List<IndexSegment>(Math.Min(meta.SegmentCount, 64));
            var dead = new List<DeadSet?>(Math.Min(meta.SegmentCount, 64));
            long next = 0;
            long live = 0;
            for (int s = 0; s < meta.SegmentCount; s++)
            {
                var (segment, deadSet) = await ReadSegmentAsync(reader).ConfigureAwait(false);
                if (next + segment.DocumentCount > IndexLimits.MaxOrdinals)
                    throw Corrupt($"the segments need more than the {IndexLimits.MaxOrdinals:N0} document ordinals of a snapshot");

                next = IndexLimits.NextStart(next, segment.DocumentCount);
                live += segment.DocumentCount - (deadSet?.Count ?? 0);
                segments.Add(segment);
                dead.Add(deadSet);
            }

            uint fileChecksum = reader.FileChecksum;
            var end = await reader.ReadSmallAsync(SnapshotFormat.End).ConfigureAwait(false);
            if (end.Length != 8 || BinaryPrimitives.ReadUInt32LittleEndian(end) != (uint)meta.SegmentCount)
                throw Corrupt("the trailer does not match the segment count");
            if (BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(4)) != fileChecksum)
                throw Corrupt("the checksum of the sections does not match the trailer: a section is missing or from another file");
            if (live != meta.DocumentCount)
                throw Corrupt($"the header says {meta.DocumentCount:N0} documents but the segments hold {live:N0} live ones");

            if (segments.Count == 0)
                return IndexSnapshot.EmptyFor(meta.Tokenization);

            CheckLiveIdsAreUnique(segments, dead);
            return new IndexSnapshot([.. segments], [.. dead], meta.Tokenization);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The least a segment takes: its header, nine more sections with their frames, and a document.
    private const int MinSegmentBytes = SnapshotWriter.SegmentHeaderBytes + 10 * SnapshotFormat.SectionFrameBytes + 4;

    internal static InvalidDataException Corrupt(string what)
        => new($"The snapshot cannot be loaded: {what}. The file is damaged or is not a snapshot of this library; rebuild the index from its source data and save the snapshot again.");

    private readonly record struct Meta(SearchTokenization Tokenization, int SegmentCount, int DocumentCount);

    private static Meta ParseMeta(byte[] payload)
    {
        var cursor = new Cursor(payload);
        if (cursor.U32("flags") != 0)
            throw Corrupt("the header sets flags that this version does not know");

        uint unicode = cursor.U32("unicode options");
        if ((unicode & ~(uint)(UnicodeMatching.Compose | UnicodeMatching.CaseFold | UnicodeMatching.RemoveDiacritics | UnicodeMatching.GraphemeBoundaries)) != 0)
            throw Corrupt($"the unicode options {unicode} are not valid");

        uint segmentCount = cursor.U32("segment count");
        uint documentCount = cursor.U32("document count");
        string indexSeparators = cursor.Text("index separators");
        string querySeparators = cursor.Text("query separators");
        cursor.Text("writer version");
        if (!cursor.AtEnd)
            throw Corrupt("the header has trailing bytes");
        if (segmentCount > IndexLimits.MaxOrdinals / 64 || documentCount > IndexLimits.MaxOrdinals)
            throw Corrupt("the header declares more segments or documents than a snapshot can hold");
        if ((segmentCount == 0) != (documentCount == 0))
            throw Corrupt("the header's segment and document counts disagree");

        return new(CreateTokenization(indexSeparators, querySeparators, (UnicodeMatching)unicode), (int)segmentCount, (int)documentCount);
    }

    // The shared presets where the separators are theirs, so a loaded index shares IndexSnapshot.Empty like a built one.
    private static SearchTokenization CreateTokenization(string indexSeparators, string querySeparators, UnicodeMatching options)
    {
        var preset = indexSeparators == SearchTokenization.Default.IndexSeparators && querySeparators == SearchTokenization.Default.QuerySeparators
            ? SearchTokenization.Default
            : indexSeparators == SearchTokenization.FileMask.IndexSeparators && querySeparators == SearchTokenization.FileMask.QuerySeparators
                ? SearchTokenization.FileMask
                : SearchTokenization.Create(indexSeparators, querySeparators);
        return options == UnicodeMatching.None ? preset : preset.WithUnicodeMatching(options);
    }

    private readonly record struct Counts(
        int Documents, int Words, int WordChars, int Runs, int PostingBytes, int BitmapWords, int SortChars, int Facets, int Dead);

    private static Counts ParseCounts(byte[] payload, SectionReaderBase reader)
    {
        if (payload.Length != SnapshotWriter.SegmentHeaderBytes)
            throw Corrupt("a segment header has the wrong size");

        var cursor = new Cursor(payload);
        long documents = cursor.U32("document count");
        long words = cursor.U32("token count");
        long wordChars = cursor.U32("token character count");
        long runs = cursor.U32("token length run count");
        long postingBytes = cursor.U32("posting byte count");
        long bitmapWords = cursor.U32("posting bitmap word count");
        long sortChars = cursor.U32("sort text character count");
        long facets = cursor.U32("facet count");
        long dead = cursor.U32("dead document count");

        if (documents < 1 || documents > IndexLimits.MaxDocumentsPerSegment)
            throw Corrupt($"a segment declares {documents:N0} documents");
        if (runs > Array.MaxLength / 2 || words > Array.MaxLength || wordChars > Array.MaxLength || postingBytes > Array.MaxLength || bitmapWords > Array.MaxLength || sortChars > Array.MaxLength)
            throw Corrupt("a segment declares an array longer than the runtime allows");
        if (words > wordChars || (words == 0) != (wordChars == 0) || (words == 0) != (runs == 0) || runs > words)
            throw Corrupt("a segment's token counts are inconsistent");
        if (postingBytes is > 0 and < PostingEncoder.Padding)
            throw Corrupt("a segment's posting bytes are shorter than their padding");
        if (facets > SnapshotFormat.MaxFacets)
            throw Corrupt($"a segment declares {facets:N0} facets");
        if (dead >= documents)
            throw Corrupt("a segment has no live document");

        long need = 4 * documents                                   // record ids
            + 8 * runs + 2 * wordChars + 8 * words                  // token runs and characters, counts and offsets
            + postingBytes + 8 * bitmapWords                        // postings
            + 4 * (documents + 1) + 2 * sortChars                   // sort texts
            + facets * (SnapshotFormat.SectionFrameBytes + 4 + 8 * documents) // facet columns, without their names
            + (dead > 0 ? SnapshotFormat.SectionFrameBytes + 8 * ((documents + 63) / 64) : 0)
            + 9 * SnapshotFormat.SectionFrameBytes;                 // the sections that are always there, after this header
        reader.RequireAvailable(need, "a segment");
        return new((int)documents, (int)words, (int)wordChars, (int)runs, (int)postingBytes, (int)bitmapWords, (int)sortChars, (int)facets, (int)dead);
    }

    private static async ValueTask<(IndexSegment Segment, DeadSet? Dead)> ReadSegmentAsync<TIo>(SectionReader<TIo> reader)
        where TIo : ISnapshotIo
    {
        var counts = ParseCounts(await reader.ReadSmallAsync(SnapshotFormat.Segment).ConfigureAwait(false), reader);
        int documents = counts.Documents;
        var recordIds = await reader.ReadArrayAsync<int>(SnapshotFormat.RecordIds, documents).ConfigureAwait(false);
        var runs = await reader.ReadArrayAsync<uint>(SnapshotFormat.TokenRuns, 2L * counts.Runs).ConfigureAwait(false);
        var wordsArray = await reader.ReadArrayAsync<char>(SnapshotFormat.TokenChars, counts.WordChars).ConfigureAwait(false);
        var postingCounts = await reader.ReadArrayAsync<int>(SnapshotFormat.PostingCounts, counts.Words).ConfigureAwait(false);
        var postingOffsets = await reader.ReadArrayAsync<int>(SnapshotFormat.PostingOffsets, counts.Words).ConfigureAwait(false);
        var postingBytes = await reader.ReadArrayAsync<byte>(SnapshotFormat.PostingBytes, counts.PostingBytes).ConfigureAwait(false);
        var postingBitmaps = await reader.ReadArrayAsync<ulong>(SnapshotFormat.PostingBitmaps, counts.BitmapWords).ConfigureAwait(false);
        var sortStarts = await reader.ReadArrayAsync<int>(SnapshotFormat.SortStarts, documents + 1L).ConfigureAwait(false);
        var sortChars = await reader.ReadArrayAsync<char>(SnapshotFormat.SortChars, counts.SortChars).ConfigureAwait(false);

        var facets = new Dictionary<string, long[]>(Math.Min(counts.Facets, 64), StringComparer.Ordinal);
        for (int f = 0; f < counts.Facets; f++)
        {
            var (name, column) = await ReadFacetAsync(reader, documents).ConfigureAwait(false);
            if (!facets.TryAdd(name, column))
                throw Corrupt($"a segment has the facet '{name}' twice");
        }

        DeadSet? dead = null;
        if (counts.Dead > 0)
        {
            var words = await reader.ReadArrayAsync<ulong>(SnapshotFormat.Dead, (documents + 63L) >> 6).ConfigureAwait(false);
            dead = CheckedDeadSet(words, documents, counts.Dead);
        }

        // Every array is read and its checksum is good; from here on the content is checked, cheapest first.
        var (wordLengths, wordEnds) = ExpandTokenLengths(runs, counts);
        ValidatePostings(documents, postingCounts, postingOffsets, postingBytes, postingBitmaps);
        ValidateSortStarts(sortStarts, sortChars.Length, documents);

        var segment = new IndexSegment(
            recordIds, wordsArray, postingBytes, postingBitmaps, postingOffsets, wordEnds, wordLengths, postingCounts,
            PackedTexts.FromArrays(sortChars, sortStarts), facets);
        for (int i = 0; i < segment.WordCount; i++)
        {
            if (segment.ExactPostings.IndexOf(segment.WordAt(i)) != i)
                throw Corrupt("a segment lists the same token twice");
        }

        var ids = segment.Ids;
        for (int local = 0; local < recordIds.Length; local++)
        {
            if (!ids.TryFind(recordIds[local], out int found) || found != local)
                throw Corrupt($"a segment holds the id {recordIds[local]} twice");
        }

        return (segment, dead);
    }

    private static async ValueTask<(string Name, long[] Column)> ReadFacetAsync<TIo>(SectionReader<TIo> reader, int documents)
        where TIo : ISnapshotIo
    {
        long length = await reader.BeginAsync(SnapshotFormat.Facet).ConfigureAwait(false);
        long nameBytes = length - 4 - 8L * documents;
        if (nameBytes < 0 || (nameBytes & 1) != 0 || nameBytes / 2 > SnapshotFormat.MaxTextChars)
            throw Corrupt("a facet section has the wrong size");

        var nameLength = new uint[1];
        await reader.ReadPartAsync(nameLength, 0, 1).ConfigureAwait(false);
        if (nameLength[0] != nameBytes / 2)
            throw Corrupt("a facet name length does not match its section");

        var name = new char[nameBytes / 2];
        await reader.ReadPartAsync(name, 0, name.Length).ConfigureAwait(false);
        var column = await reader.ReadPartsAsync<long>(documents).ConfigureAwait(false);
        await reader.EndAsync().ConfigureAwait(false);
        return (new string(name), column);
    }

    private static DeadSet CheckedDeadSet(ulong[] words, int documents, int count)
    {
        long bits = 0;
        foreach (ulong word in words)
            bits += BitOperations.PopCount(word);

        if (bits != count)
            throw Corrupt("a dead set holds a different number of documents than its header says");
        if ((documents & 63) != 0 && (words[^1] >> (documents & 63)) != 0)
            throw Corrupt("a dead set marks a document that the segment does not have");

        return DeadSet.FromWords(words, documents, count);
    }

    // The lengths of the tokens, one per token, and where each ends, from the runs of equal length (IndexSegment,
    // Data layout: descending).
    private static (int[] Lengths, int[] Ends) ExpandTokenLengths(uint[] runs, Counts counts)
    {
        long words = 0;
        long chars = 0;
        long previous = long.MaxValue;
        for (int r = 0; r < runs.Length; r += 2)
        {
            long length = runs[r];
            long count = runs[r + 1];
            if (length < 1 || length >= previous || count < 1)
                throw Corrupt("the token lengths are not positive and strictly descending");

            previous = length;
            words += count;
            chars += length * count;
            if (words > counts.Words || chars > counts.WordChars)
                throw Corrupt("the token length runs describe more tokens than the segment holds");
        }

        if (words != counts.Words || chars != counts.WordChars)
            throw Corrupt("the token length runs do not add up to the token counts");

        var lengths = new int[counts.Words];
        var ends = new int[counts.Words];
        int position = 0;
        int end = 0;
        for (int r = 0; r < runs.Length; r += 2)
        {
            for (int n = 0; n < (int)runs[r + 1]; n++)
            {
                end += (int)runs[r];
                lengths[position] = (int)runs[r];
                ends[position++] = end;
            }
        }

        return (lengths, ends);
    }

    private static void ValidateSortStarts(int[] starts, int chars, int documents)
    {
        if (starts[0] != 0 || starts[documents] != chars)
            throw Corrupt("the sort texts do not start at 0 and end at the end of their characters");

        for (int i = 1; i < starts.Length; i++)
        {
            if (starts[i] < starts[i - 1])
                throw Corrupt("the sort text boundaries do not ascend");
        }
    }

    // Walks every posting list the way PostingList reads it and checks what that reading assumes (PostingList, Data
    // layout, and PostingEncoder.PlanList for the order in which the lists are placed).
    internal static void ValidatePostings(int documents, int[] counts, int[] offsets, byte[] bytes, ulong[] bitmaps)
    {
        int packedEnd = bytes.Length == 0 ? 0 : bytes.Length - PostingEncoder.Padding;
        long nextByte = 0;
        long nextWord = 0;
        int documentWords = (documents + 63) >> 6;
        for (int i = 0; i < counts.Length; i++)
        {
            int count = counts[i];
            int start = offsets[i];
            if (count < 1 || count > documents)
                throw Corrupt($"token {i} has {count} documents in a segment of {documents}");

            if (count == 1)
            {
                if ((uint)start >= (uint)documents)
                    throw Corrupt($"token {i} names the document {start} in a segment of {documents}");
                continue;
            }

            if (start >= 0)
            {
                if (start != nextByte)
                    throw Corrupt($"the packed list of token {i} does not start where the previous list ended");

                nextByte = ValidatePackedList(bytes, packedEnd, start, count, documents, i);
                continue;
            }

            long first = ~(long)start;
            if (first != nextWord || first >= bitmaps.Length)
                throw Corrupt($"the bitmap of token {i} does not start where the previous list ended");

            ulong header = bitmaps[first];
            long firstWord = (uint)header;
            long wordCount = (long)(header >> 32);
            if (wordCount < 1 || first + 1 + wordCount > bitmaps.Length || firstWord + wordCount > documentWords)
                throw Corrupt($"the bitmap of token {i} is out of range");

            var words = bitmaps.AsSpan((int)first + 1, (int)wordCount);
            long bits = 0;
            foreach (ulong word in words)
                bits += BitOperations.PopCount(word);

            if (bits != count)
                throw Corrupt($"the bitmap of token {i} holds {bits} documents, not {count}");
            if ((documents & 63) != 0 && firstWord + wordCount == documentWords && (words[^1] >> (documents & 63)) != 0)
                throw Corrupt($"the bitmap of token {i} marks a document that the segment does not have");

            nextWord = first + 1 + wordCount;
        }

        if (nextByte != packedEnd || nextWord != bitmaps.Length)
            throw Corrupt("the posting arrays are longer than the lists that use them");
    }

    // The offset after the packed list that starts at start.
    private static int ValidatePackedList(byte[] bytes, int packedEnd, int start, int count, int documents, int token)
    {
        int position = start;
        long ordinal = -1;
        for (int remaining = count; remaining > 0; remaining -= PostingEncoder.BlockSize)
        {
            if (position >= packedEnd)
                throw Corrupt($"the packed list of token {token} runs past the end of the posting bytes");

            int width = bytes[position++];
            if (width > 29)
                throw Corrupt($"the packed list of token {token} has a block of width {width}");

            int n = Math.Min(PostingEncoder.BlockSize, remaining);
            int blockBytes = (n * width + 7) >> 3;
            if (blockBytes > packedEnd - position)
                throw Corrupt($"the packed list of token {token} runs past the end of the posting bytes");

            // The 8-byte read of the last gap ends inside the padding that follows the lists.
            ulong mask = (1UL << width) - 1;
            var block = bytes.AsSpan(position);
            int bit = 0;
            for (int i = 0; i < n; i++)
            {
                ordinal += (long)((BinaryPrimitives.ReadUInt64LittleEndian(block[(bit >> 3)..]) >> (bit & 7)) & mask) + 1;
                bit += width;
            }

            if (ordinal >= documents)
                throw Corrupt($"the packed list of token {token} names a document beyond the segment");

            position += blockBytes;
        }

        return position;
    }

    // Live ids across segments are distinct, which the updater relies on to find the one live copy of an id.
    private static void CheckLiveIdsAreUnique(List<IndexSegment> segments, List<DeadSet?> dead)
    {
        if (segments.Count < 2)
            return;

        long live = 0;
        for (int s = 0; s < segments.Count; s++)
            live += segments[s].DocumentCount - (dead[s]?.Count ?? 0);

        // Open addressing, at most half full; a slot holds the id and a bit that marks it used.
        int capacity = 4;
        while (capacity < live * 2)
            capacity <<= 1;

        var slots = new long[capacity];
        int mask = capacity - 1;
        int shift = IdIndex.ShiftFor(capacity);
        for (int s = 0; s < segments.Count; s++)
        {
            var ids = segments[s].RecordIds;
            for (int local = 0; local < ids.Length; local++)
            {
                if (dead[s]?.Contains(local) == true)
                    continue;

                long entry = (uint)ids[local] | (1L << 32);
                int slot = IdIndex.Hash(ids[local], shift);
                while (slots[slot] != 0)
                {
                    if (slots[slot] == entry)
                        throw Corrupt($"the id {ids[local]} is live in two segments");

                    slot = (slot + 1) & mask;
                }

                slots[slot] = entry;
            }
        }
    }

    // Reads the numbers and texts of a small payload that has been read completely.
    private ref struct Cursor(byte[] payload)
    {
        private readonly ReadOnlySpan<byte> _bytes = payload;
        private int _position;

        internal readonly bool AtEnd => _position == _bytes.Length;

        internal uint U32(string what)
        {
            if (_bytes.Length - _position < 4)
                throw Corrupt($"the {what} is cut off");

            uint value = BinaryPrimitives.ReadUInt32LittleEndian(_bytes[_position..]);
            _position += 4;
            return value;
        }

        internal string Text(string what)
        {
            uint length = U32(what);
            if (length > SnapshotFormat.MaxTextChars || (_bytes.Length - _position) / 2 < length)
                throw Corrupt($"the {what} is longer than the header");

            string text = new(MemoryMarshal.Cast<byte, char>(_bytes.Slice(_position, (int)length * 2)));
            _position += (int)length * 2;
            return text;
        }
    }

    // What ParseCounts needs of a reader without its type parameter.
    private abstract class SectionReaderBase
    {
        internal abstract void RequireAvailable(long bytes, string what);
    }

    private sealed class SectionReader<TIo> : SectionReaderBase where TIo : ISnapshotIo
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer;
        private readonly CancellationToken _cancellationToken;
        private readonly bool _sizeKnown;
        private long _available;
        private uint _checksum;
        private long _sectionLeft;
        private uint _sectionTag;

        internal SectionReader(Stream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            _stream = stream;
            _buffer = buffer;
            _cancellationToken = cancellationToken;
            try
            {
                if (stream.CanSeek)
                {
                    _available = Math.Max(0, stream.Length - stream.Position);
                    _sizeKnown = true;
                }
            }
            catch (NotSupportedException)
            {
            }
        }

        // The checksum of the checksums of the sections read so far.
        internal uint FileChecksum { get; private set; }

        // Throws when the stream is known to hold fewer bytes than a header declares; a stream of unknown size cannot
        // say.
        internal override void RequireAvailable(long bytes, string what)
        {
            if (_sizeKnown && bytes > _available)
                throw Corrupt($"{what} declare {bytes:N0} bytes but only {_available:N0} remain in the stream");
        }

        private async ValueTask FillAsync(int count)
        {
            try
            {
                await TIo.ReadExactAsync(_stream, _buffer.AsMemory(0, count), _cancellationToken).ConfigureAwait(false);
            }
            catch (EndOfStreamException)
            {
                throw Corrupt("the stream ends before the snapshot does");
            }
        }

        internal async ValueTask ReadHeaderAsync()
        {
            await FillAsync(SnapshotFormat.HeaderBytes).ConfigureAwait(false);
            if (!_buffer.AsSpan(0, 8).SequenceEqual(SnapshotFormat.Magic))
                throw new InvalidDataException("The stream is not a SearchEngine.Sharp snapshot: it does not start with the snapshot signature.");

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(8));
            if (version != SnapshotFormat.Version)
            {
                throw new InvalidDataException(
                    $"The snapshot has format version {version}, and this version of SearchEngine.Sharp reads format version {SnapshotFormat.Version} only. "
                    + "Rebuild the index from its source data and save the snapshot again.");
            }

            _available -= SnapshotFormat.HeaderBytes;
        }

        // Reads the frame of the next section, which must have the tag, and returns its payload length.
        internal async ValueTask<long> BeginAsync(uint tag)
        {
            await FillAsync(12).ConfigureAwait(false);
            _checksum = Crc32C.Append(0, _buffer.AsSpan(0, 12));
            uint found = BinaryPrimitives.ReadUInt32LittleEndian(_buffer);
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(_buffer.AsSpan(4));
            if (found != tag)
                throw Corrupt($"expected the section {SnapshotFormat.TagName(tag)} but found {SnapshotFormat.TagName(found)}");
            if (length > (ulong)long.MaxValue || (_sizeKnown && (long)length > _available - 12 - 4))
                throw Corrupt($"the section {SnapshotFormat.TagName(tag)} declares {length:N0} bytes but only {Math.Max(0, _available - 16):N0} remain in the stream");

            _sectionTag = tag;
            _sectionLeft = (long)length;
            _available -= 12;
            return _sectionLeft;
        }

        // Reads count elements of the current section into array[start..], checking them against the section length.
        internal async ValueTask ReadPartAsync<T>(T[] array, int start, int count) where T : unmanaged
        {
            int size = Unsafe.SizeOf<T>();
            long bytes = (long)count * size;
            if (bytes > _sectionLeft)
                throw Corrupt($"the section {SnapshotFormat.TagName(_sectionTag)} is shorter than its contents");

            int perChunk = SnapshotFormat.ChunkBytes / size;
            for (int done = 0; done < count; done += perChunk)
            {
                int n = Math.Min(perChunk, count - done);
                await FillAsync(n * size).ConfigureAwait(false);
                _checksum = Crc32C.Append(_checksum, _buffer.AsSpan(0, n * size));
                CopyFromBuffer(array, start + done, n);
            }

            _sectionLeft -= bytes;
            _available -= bytes;
        }

        private void CopyFromBuffer<T>(T[] array, int start, int count) where T : unmanaged
            => _buffer.AsSpan(0, count * Unsafe.SizeOf<T>()).CopyTo(MemoryMarshal.AsBytes(array.AsSpan(start, count)));

        // Reads the rest of the current section, which holds count elements, into a new array. A stream of unknown size
        // does not vouch for count, so a large array grows as its data arrives (Cost above).
        internal async ValueTask<T[]> ReadPartsAsync<T>(int count) where T : unmanaged
        {
            int size = Unsafe.SizeOf<T>();
            if (count * (long)size != _sectionLeft)
                throw Corrupt($"the section {SnapshotFormat.TagName(_sectionTag)} does not have the length its header implies");

            int first = _sizeKnown ? count : (int)Math.Min(count, SnapshotFormat.FirstGrowthBytes / size);
            var array = new T[first];
            int filled = 0;
            while (true)
            {
                await ReadPartAsync(array, filled, array.Length - filled).ConfigureAwait(false);
                filled = array.Length;
                if (filled == count)
                    return array;

                Array.Resize(ref array, (int)Math.Min(count, filled * 2L));
            }
        }

        // Checks the checksum of the current section; it must have been read completely.
        internal async ValueTask EndAsync()
        {
            if (_sectionLeft != 0)
                throw Corrupt($"the section {SnapshotFormat.TagName(_sectionTag)} is longer than its contents");

            await FillAsync(4).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(_buffer) != _checksum)
                throw Corrupt($"the checksum of the section {SnapshotFormat.TagName(_sectionTag)} does not match: the data is damaged");

            FileChecksum = Crc32C.Append(FileChecksum, _buffer.AsSpan(0, 4));
            _available -= 4;
        }

        // A section that holds exactly count elements of one type.
        internal async ValueTask<T[]> ReadArrayAsync<T>(uint tag, long count) where T : unmanaged
        {
            long length = await BeginAsync(tag).ConfigureAwait(false);
            if (length != count * Unsafe.SizeOf<T>())
                throw Corrupt($"the section {SnapshotFormat.TagName(tag)} has {length:N0} bytes, not the {count * Unsafe.SizeOf<T>():N0} that the segment header implies");

            var array = await ReadPartsAsync<T>((int)count).ConfigureAwait(false);
            await EndAsync().ConfigureAwait(false);
            return array;
        }

        // A section of at most MaxSmallSectionBytes, read completely.
        internal async ValueTask<byte[]> ReadSmallAsync(uint tag)
        {
            long length = await BeginAsync(tag).ConfigureAwait(false);
            if (length > SnapshotFormat.MaxSmallSectionBytes)
                throw Corrupt($"the section {SnapshotFormat.TagName(tag)} declares {length:N0} bytes");

            var payload = GC.AllocateUninitializedArray<byte>((int)length);
            await ReadPartAsync(payload, 0, payload.Length).ConfigureAwait(false);
            await EndAsync().ConfigureAwait(false);
            return payload;
        }
    }
}
