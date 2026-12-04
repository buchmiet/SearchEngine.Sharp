using SearchEngine.Index;
using SearchEngine.Sorting;

namespace SearchEngine.Snapshots;

// An ordered list of immutable segments and, for each, the set of its documents that were removed or replaced after
// it was built. IndexSnapshotBuilder builds a snapshot with one segment. IndexUpdater publishes a new segment for
// every change and merges neighbouring segments in the background (IndexUpdater, Cost).
//
// ── Data layout ──
// The documents of the snapshot have ordinals: the segment i owns the range that starts at Offsets[i], and a segment
// starts on a multiple of 64 so that one bitset with one bit per ordinal covers all segments and the dead documents
// of a segment can be cleared a word at a time. The operators of a query combine the bitsets without knowing about
// segments (IndexSegment, Data layout, has the layout of one segment, whose postings are local). The 0-63 ordinals
// between the end of a segment and the start of the next one belong to no document: like a dead ordinal, a query
// clears them once, before anything reads hits out of its bitset (RemoveDeadOrdinals). Operators work bit by bit, so
// the live bits are right whatever those bits hold until then. The paths that read posting lists directly skip the
// dead documents (LivePostings).
//
// ── Thread safety ──
// A snapshot never changes after construction except for derived structures built on first use. The segments build
// theirs (IndexSegment, Thread safety); the snapshot adds the natural order of the documents outside the largest
// segment (OtherOrder), built the same way. The distinct-token count (UniqueWordCount) takes no lock: concurrent
// first readers may each count it and write the same value.

/// <summary>
/// An immutable index built by <see cref="IndexSnapshotBuilder"/> or an <see cref="IndexUpdater"/>. Any number of
/// threads may query one snapshot at once.
/// </summary>
/// <remarks>
/// The content never changes after construction. The lookup structures for <see cref="WordMatchMethod.Within"/>
/// terms and for <see cref="SearchSortMode.NaturalSortAscending"/> are built on first use; concurrent first callers
/// wait for that build. A snapshot that an <see cref="IndexUpdater"/> publishes after a change shares almost all of
/// its content, and those structures, with the snapshot before it.
/// </remarks>
public sealed class IndexSnapshot
{
    /// <summary>
    /// Gets a shared empty snapshot that uses <see cref="SearchTokenization.Default"/>.
    /// </summary>
    public static readonly IndexSnapshot Empty = new([], [], SearchTokenization.Default);

    // An empty snapshot that keeps the given tokenization, so an index emptied by its updater still carries the preset
    // it was configured with. The default preset shares Empty.
    internal static IndexSnapshot EmptyFor(SearchTokenization tokenization)
        => ReferenceEquals(tokenization, SearchTokenization.Default) ? Empty : new([], [], tokenization);

    // The segments in snapshot order. Every segment holds at least one live document.
    internal readonly IndexSegment[] Segments;

    // The ordinal of the first document of each segment, ascending, a multiple of 64.
    internal readonly int[] Offsets;

    // The dead documents of each segment, or null for a segment without any.
    internal readonly DeadSet?[] Dead;

    // The index of the largest segment: the one whose sort permutation the natural order walks (OtherOrder).
    internal readonly int PrimaryIndex;

    // The number of ordinals, dead and unused ones included: the length of a query bitset.
    internal int OrdinalCount { get; }

    /// <summary>Gets the preset this snapshot was built with. Every query on the snapshot uses it.</summary>
    public SearchTokenization Tokenization { get; }

    /// <summary>Gets the number of documents in the snapshot.</summary>
    public int DocumentCount { get; }

    /// <summary>Gets the number of distinct tokens across all documents of the snapshot.</summary>
    /// <remarks>Counted on first read when the snapshot has more than one segment or a dead document.</remarks>
    public int UniqueWordCount
    {
        get
        {
            int count = Volatile.Read(ref _uniqueWordCount);
            if (count < 0)
                Volatile.Write(ref _uniqueWordCount, count = CountUniqueWords());
            return count;
        }
    }

    private int _uniqueWordCount = -1;

    // The arrays are kept, not copied: the caller must not change them afterwards.
    internal IndexSnapshot(IndexSegment[] segments, DeadSet?[] dead, SearchTokenization tokenization)
    {
        Segments = segments;
        Dead = dead;
        Tokenization = tokenization;
        Offsets = new int[segments.Length];
        long next = 0;
        int documents = 0;
        int largest = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            int length = segments[i].DocumentCount;
            IndexLimits.CheckOrdinals(next + length);
            Offsets[i] = (int)next;
            next = IndexLimits.NextStart(next, length);
            documents += length - (dead[i]?.Count ?? 0);
            if (length > segments[largest].DocumentCount)
                largest = i;
        }

        PrimaryIndex = largest;
        OrdinalCount = segments.Length == 0 ? 0 : Offsets[^1] + segments[^1].DocumentCount;
        DocumentCount = documents;
    }

    /// <summary>
    /// Builds the requested lookup structures now, on the calling thread, instead of on the first query that needs
    /// them.
    /// </summary>
    /// <param name="structures">The structures to build; those already built are left as they are.</param>
    /// <remarks>
    /// Every segment is warmed, however small. <see cref="WarmUpStructures.NaturalSort"/> builds the order of the largest
    /// segment and that of the documents outside it, which belongs to this snapshot only. The call can take seconds on
    /// millions of documents and does not block queries; a query that needs a structure under construction waits for
    /// that build. Safe to call from several threads. <see cref="IndexUpdaterOptions.WarmUp"/> warms in the background
    /// without a call.
    /// </remarks>
    public void WarmUp(WarmUpStructures structures)
    {
        var perSegment = structures & ~WarmUpStructures.NaturalSort;
        foreach (var segment in Segments)
            segment.Warm(perSegment);

        // Only the largest segment has a permutation that a natural sort reads.
        if (structures.HasFlag(WarmUpStructures.NaturalSort) && Segments.Length > 0)
        {
            Primary.Warm(WarmUpStructures.NaturalSort);
            _ = OtherOrder;
        }
    }

    // The largest segment; its sort permutation is the backbone of the natural order.
    internal IndexSegment Primary => Segments[PrimaryIndex];

    // The index in Segments of the segment that holds the ordinal.
    internal int SegmentIndexOf(int ordinal)
    {
        var offsets = Offsets;
        if (offsets.Length == 1)
            return 0;

        int low = 0;
        int high = offsets.Length - 1;
        while (low < high)
        {
            int middle = (low + high + 1) >> 1;
            if (offsets[middle] <= ordinal)
                low = middle;
            else
                high = middle - 1;
        }

        return low;
    }

    internal int RecordIdAt(int ordinal)
    {
        int s = SegmentIndexOf(ordinal);
        return Segments[s].RecordIds[ordinal - Offsets[s]];
    }

    // Ordinals of the live documents that contain exactly this token, ascending.
    internal LivePostings PostingsOf(string word) => new(this, word);

    // Clears the bits of the dead documents and of the unused ordinals between segments, once per query (Data layout
    // above).
    internal void RemoveDeadOrdinals(FastBitSet results)
    {
        for (int s = 0; s < Segments.Length; s++)
        {
            int length = Segments[s].DocumentCount;
            int firstWord = Offsets[s] >> 6;
            int words = (length + 63) >> 6;
            if (Dead[s] is { } dead)
            {
                for (int c = 0; c < dead.ChunkCount; c++)
                {
                    if (dead.ChunkAt(c) is not { } chunk)
                        continue;

                    int chunkWords = Math.Min(DeadSet.ChunkWords, words - c * DeadSet.ChunkWords);
                    results.ExceptWithWords(firstWord + c * DeadSet.ChunkWords, chunk.AsSpan(0, chunkWords));
                }
            }

            // The last segment ends at the end of the bitset; any other one is followed by unused ordinals.
            int used = length & 63;
            if (used != 0 && s < Segments.Length - 1)
                results.KeepBitsOfWord(firstWord + words - 1, (1UL << used) - 1);
        }
    }

    // The documents outside the largest segment in natural order, placed among the documents of its sort permutation.
    private OtherNaturalOrder? _otherOrder;
    private object? _otherOrderBuildLock;

    // Null when the snapshot has one segment. Built on first use (Thread safety above); it builds the permutation
    // of the largest segment, which outlives this snapshot.
    internal OtherNaturalOrder? OtherOrder
        => Segments.Length < 2
            ? null
            : Volatile.Read(ref _otherOrder)
              ?? LazyInitializer.EnsureInitialized(ref _otherOrder, ref _otherOrderBuildLock, BuildOtherNaturalOrder);

    // Every publish of a change makes a new snapshot, so this runs once per snapshot that a natural sort walks: one key
    // per live document outside the largest segment, then NaturalOrder.CountBefore (its cost is noted there).
    private OtherNaturalOrder BuildOtherNaturalOrder()
    {
        int count = 0;
        for (int s = 0; s < Segments.Length; s++)
        {
            if (s != PrimaryIndex)
                count += Segments[s].DocumentCount - (Dead[s]?.Count ?? 0);
        }

        var ordinals = new int[count];
        int n = 0;
        for (int s = 0; s < Segments.Length; s++)
        {
            if (s == PrimaryIndex)
                continue;

            for (int local = 0; local < Segments[s].DocumentCount; local++)
            {
                if (Dead[s] is not { } dead || !dead.Contains(local))
                    ordinals[n++] = Offsets[s] + local;
            }
        }

        var keys = new string[count];
        NaturalOrder.Sort(ordinals, this, keys);

        var ids = new int[count];
        for (int i = 0; i < count; i++)
            ids[i] = RecordIdAt(ordinals[i]);

        var primaryRanks = new int[count];
        NaturalOrder.CountBefore(Primary.GetSortedPermutation(), Primary, keys, ids, primaryRanks);
        return new(ordinals, primaryRanks);
    }

    /// <summary>
    /// Writes the snapshot to a stream in the snapshot file format (see docs/serialization.md), so that an application
    /// can load it on its next start instead of building the index from its source data.
    /// </summary>
    /// <param name="stream">A writable stream. It is not flushed or disposed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> does not support writing.</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian.</exception>
    /// <remarks>
    /// <para>The file is a point-in-time copy of this snapshot as it is: its segments, their dead documents, and the
    /// tokenization. It holds the ids, the tokens and their postings, the sort texts and the facet values, but not
    /// the names that were indexed. Writing takes time linear in the size of the snapshot and memory for a buffer of
    /// 256 KiB, a few small arrays, and one bit per document for a segment with dead documents. Other threads may
    /// query the snapshot and publish new ones meanwhile.</para>
    /// <para>The same snapshot always produces the same bytes. The file is not an update log: it holds nothing that
    /// changed after this snapshot was published. A write that fails leaves a partial file in the stream; write to a
    /// temporary file and move it into place when the call returns to replace a file atomically. To drop dead
    /// documents and merge segments first, write <see cref="Compact"/>.</para>
    /// </remarks>
    public void WriteTo(Stream stream)
    {
        CheckWritable(stream);
        SnapshotWriter.WriteAsync<SyncIo>(this, stream, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>Writes the snapshot to a stream asynchronously. See <see cref="WriteTo(Stream)"/>.</summary>
    /// <param name="stream">A writable stream. It is not flushed or disposed.</param>
    /// <param name="cancellationToken">Cancels the write, which then leaves a partial file in the stream.</param>
    /// <returns>A task that completes when the whole file has been written to <paramref name="stream"/>.</returns>
    /// <inheritdoc cref="WriteTo(Stream)" path="/exception"/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public Task WriteToAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        CheckWritable(stream);
        return SnapshotWriter.WriteAsync<AsyncIo>(this, stream, cancellationToken).AsTask();
    }

    /// <summary>
    /// Reads a snapshot that <see cref="WriteTo(Stream)"/> wrote.
    /// </summary>
    /// <param name="stream">A readable stream positioned at the start of the file. It is not disposed, and after the
    /// call it is positioned right after the file.</param>
    /// <returns>A snapshot that answers every query like the one that was written, and that
    /// <see cref="IndexUpdater.FromSnapshot(IndexSnapshotProvider, IndexSnapshot)"/> can continue.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> does not support reading.</exception>
    /// <exception cref="InvalidDataException">The stream does not hold a snapshot of this format version, is cut
    /// short, or is damaged: a checksum or a structural check failed. A file of another format version is rejected
    /// with a message that says to rebuild the index and save it again; there is no conversion between versions.
    /// Nothing is returned for a damaged file, and nothing it declares is allocated before the stream has delivered the
    /// bytes (for a seekable stream, before they are known to be there).</exception>
    /// <exception cref="PlatformNotSupportedException">The processor is big-endian, or the snapshot uses
    /// <see cref="UnicodeMatching.Compose"/> or <see cref="UnicodeMatching.RemoveDiacritics"/> and the process runs in
    /// globalization-invariant mode.</exception>
    /// <remarks>
    /// <para>Every length, offset and count is checked, and every posting list is decoded, so a snapshot that is
    /// returned does not fail later on a structure the file got wrong. The checksums catch damage; they do not
    /// authenticate the file, and a file written to pass the checks can still answer queries wrongly (the texts
    /// the postings came from are not in it). Load only files that your application wrote.</para>
    /// <para>The load reads the stream once, front to back, and takes time linear in the size of the file: it
    /// allocates each array once at its final size, rebuilds the token lookup table and the id table of each segment,
    /// and leaves the lazily built structures (<see cref="WordMatchMethod.Within"/> lookup, natural sort order) to the
    /// first query that needs them. The memory the load holds at its peak is the snapshot plus a 256 KiB buffer; on a
    /// stream that cannot report its length, an array larger than 1 MiB is grown while it is read and can briefly hold
    /// twice its size.</para>
    /// </remarks>
    public static IndexSnapshot ReadFrom(Stream stream)
    {
        CheckReadable(stream);
        return SnapshotReader.ReadAsync<SyncIo>(stream, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>Reads a snapshot asynchronously. See <see cref="ReadFrom(Stream)"/>.</summary>
    /// <param name="stream">A readable stream positioned at the start of the file.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>A task that returns the snapshot.</returns>
    /// <inheritdoc cref="ReadFrom(Stream)" path="/exception"/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Task<IndexSnapshot> ReadFromAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        CheckReadable(stream);
        return SnapshotReader.ReadAsync<AsyncIo>(stream, cancellationToken).AsTask();
    }

    /// <summary>
    /// Returns a snapshot with the same live documents in one segment and without dead documents.
    /// </summary>
    /// <returns>This snapshot when it already has one segment and no dead document; otherwise a new snapshot. Query
    /// results and their order (<see cref="SearchSortMode.SnapshotOrder"/>) are the same.</returns>
    /// <remarks>
    /// The segments are merged as the <see cref="IndexUpdater"/> merges them in the background, which takes time
    /// linear in the postings of the snapshot (about half a second for a million documents). A file written
    /// from the result is smaller when the index has had many changes, and loads into one segment, whose queries do not
    /// combine segments; <see cref="WriteTo(Stream)"/> of the snapshot itself is faster and keeps the layout.
    /// </remarks>
    public IndexSnapshot Compact()
    {
        if (Segments.Length == 0 || (Segments.Length == 1 && Dead[0] is null))
            return this;

        var merged = SegmentMerger.Merge(Segments, Dead);
        return merged.DocumentCount == 0 ? EmptyFor(Tokenization) : new IndexSnapshot([merged], [null], Tokenization);
    }

    private static void CheckWritable(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
            throw new ArgumentException("The stream does not support writing.", nameof(stream));
    }

    private static void CheckReadable(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("The stream does not support reading.", nameof(stream));
    }

    // A token counts while one of its documents is live.
    private int CountUniqueWords()
    {
        if (Segments.Length == 1 && Dead[0] is null)
            return Segments[0].WordCount;

        // The set owns one string per distinct token; the lookup by span allocates it only for a token not seen yet.
        HashSet<string> words = [with(StringComparer.Ordinal)];
        var lookup = words.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int s = 0; s < Segments.Length; s++)
        {
            var segment = Segments[s];
            var dead = Dead[s];
            for (int i = 0; i < segment.WordCount; i++)
            {
                if (dead is null)
                {
                    lookup.Add(segment.WordAt(i));
                    continue;
                }

                foreach (int local in segment.PostingsAt(i))
                {
                    if (!dead.Contains(local))
                    {
                        lookup.Add(segment.WordAt(i));
                        break;
                    }
                }
            }
        }

        return words.Count;
    }
}

// The live documents outside the largest segment in natural order (Ordinals, snapshot ordinals) and, for each, the
// number of documents of the sort permutation of the largest segment that come before it (PrimaryRanks, ascending).
// Dead documents of the largest segment are counted too: they stay in the permutation, and queries skip them because
// their bits are cleared.
internal sealed class OtherNaturalOrder(int[] ordinals, int[] primaryRanks)
{
    internal int[] Ordinals { get; } = ordinals;

    internal int[] PrimaryRanks { get; } = primaryRanks;
}
