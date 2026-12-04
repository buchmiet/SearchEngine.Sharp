using System.Runtime.InteropServices;
using SearchEngine.Filters;
using SearchEngine.Index;
using SearchEngine.Text;
using SearchEngine.Tokenizer;

namespace SearchEngine.Snapshots;

// Builds one IndexSegment (its layout: IndexSegment, Data layout) in three phases:
//
// Phase 1: the inverted index (token → document ordinals). The text of each document is folded and tokenized. One
//   HashSet<string>, cleared for every document, keeps the distinct tokens of the current document, so a token that
//   occurs twice in a document gives one posting. Tokens are canonicalized through WordStringPool, so a token that
//   occurs in many documents is one string instance.
// Phase 2: sort the tokens by descending length.
// Phase 3: pack the tokens and posting lists into the flat arrays; the lists are compressed (PostingEncoder).
//
// The bigram index is not built here (IndexSegment.BigramWordIndices).

/// <summary>
/// Builds an <see cref="IndexSnapshot"/> from a set of entries without an <see cref="IndexUpdater"/>.
/// </summary>
/// <remarks>
/// <para>The build takes time and memory linear in the total length of the search texts, plus sorting the distinct
/// tokens. Each call is independent and safe to run on several threads at once.</para>
/// <para>An id names one document, so an id that occurs twice in the entries throws
/// <see cref="ArgumentException"/>. The check is skipped for an <see cref="IDictionary{TKey, TValue}"/> or an
/// <see cref="IReadOnlyDictionary{TKey, TValue}"/>, whose keys are unique.</para>
/// <para>The progress values are percentages: the first half covers reading the entries, the second half packing
/// the tokens. <see cref="IProgress{T}.Report"/> is called on the building thread when the value reaches a new whole
/// percent, so a build of any size makes at most 102 reports, and the last report is 100, made when the snapshot is
/// complete. Each value is the total progress so far, so a handler that skips reports loses nothing. When the
/// entries do not expose their count without enumerating, the first half is reported once, as 50, after they are
/// read. No entries give a single report of 100.</para>
/// <para>To query a snapshot built here, return it from your own <see cref="IIndexSnapshotProvider"/> and pass that
/// provider to <see cref="SearchEngineSharp"/>.</para>
/// </remarks>
public static class IndexSnapshotBuilder
{
    /// <summary>Builds a snapshot with <see cref="SearchTokenization.Default"/> from string entries.</summary>
    /// <inheritdoc cref="Build(IEnumerable{KeyValuePair{int, string}}, SearchTokenization, IProgress{float}?)"
    ///     path="/param[@name='entries']|/returns|/exception[@cref='T:System.ArgumentException']"/>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is <see langword="null"/>.</exception>
    public static IndexSnapshot Build(IEnumerable<KeyValuePair<int, string>> entries)
        => Build(entries, SearchTokenization.Default);

    /// <inheritdoc cref="Build(IEnumerable{KeyValuePair{int, string}}, SearchTokenization, IProgress{float}?)"
    ///     path="/*[not(self::param[@name='progress'])]"/>
    public static IndexSnapshot Build(IEnumerable<KeyValuePair<int, string>> entries, SearchTokenization tokenization)
        => Build(entries, tokenization, progress: null);

    /// <summary>Builds a snapshot with <see cref="SearchTokenization.Default"/> from string entries.</summary>
    /// <inheritdoc cref="Build(IEnumerable{KeyValuePair{int, string}}, SearchTokenization, IProgress{float}?)"
    ///     path="/param[@name!='tokenization']|/returns|/exception[@cref='T:System.ArgumentException']"/>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is <see langword="null"/>.</exception>
    public static IndexSnapshot Build(IEnumerable<KeyValuePair<int, string>> entries, IProgress<float>? progress)
        => Build(entries, SearchTokenization.Default, progress);

    /// <summary>
    /// Builds a snapshot from string entries: each text is searched and sorted, and the entries have no facets.
    /// </summary>
    /// <param name="entries">The documents, keyed by the id that queries return. They are enumerated once, in the
    /// order that becomes <see cref="SearchSortMode.SnapshotOrder"/>.</param>
    /// <param name="tokenization">The preset that splits and folds the text. The snapshot keeps it for its
    /// queries.</param>
    /// <param name="progress">Receives the build progress from 0 to 100, or <see langword="null"/>.</param>
    /// <returns>The new snapshot. No entries give an empty snapshot that keeps the preset.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> or <paramref name="tokenization"/> is
    /// <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An id occurs more than once in <paramref name="entries"/>, or an entry is
    /// <see langword="null"/>.</exception>
    public static IndexSnapshot Build(
        IEnumerable<KeyValuePair<int, string>> entries,
        SearchTokenization tokenization,
        IProgress<float>? progress)
    {
        ArgumentNullException.ThrowIfNull(tokenization);
        return Snapshot(BuildCore(entries, tokenization.FoldIndexText, static text => text, static _ => null, tokenization, progress), tokenization);
    }

    /// <summary>Builds a snapshot with <see cref="SearchTokenization.Default"/> from <see cref="IndexedEntry"/>
    /// values.</summary>
    /// <inheritdoc cref="Build(IEnumerable{KeyValuePair{int, string}}, SearchTokenization, IProgress{float}?)"
    ///     path="/param[@name='entries']|/returns|/exception[@cref='T:System.ArgumentException']"/>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is <see langword="null"/>.</exception>
    public static IndexSnapshot Build(IEnumerable<KeyValuePair<int, IndexedEntry>> entries)
        => Build(entries, SearchTokenization.Default);

    /// <summary>Builds a snapshot from <see cref="IndexedEntry"/> values.</summary>
    /// <inheritdoc cref="Build(IEnumerable{KeyValuePair{int, string}}, SearchTokenization, IProgress{float}?)"
    ///     path="/*[not(self::summary) and not(self::param[@name='progress'])]"/>
    public static IndexSnapshot Build(IEnumerable<KeyValuePair<int, IndexedEntry>> entries, SearchTokenization tokenization)
        => Build(entries, tokenization, progress: null);

    /// <summary>Builds a snapshot with <see cref="SearchTokenization.Default"/> from <see cref="IndexedEntry"/>
    /// values.</summary>
    /// <inheritdoc cref="Build(IEnumerable{KeyValuePair{int, string}}, SearchTokenization, IProgress{float}?)"
    ///     path="/param[@name!='tokenization']|/returns|/exception[@cref='T:System.ArgumentException']"/>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is <see langword="null"/>.</exception>
    public static IndexSnapshot Build(IEnumerable<KeyValuePair<int, IndexedEntry>> entries, IProgress<float>? progress)
        => Build(entries, SearchTokenization.Default, progress);

    /// <summary>Builds a snapshot from <see cref="IndexedEntry"/> values.</summary>
    /// <inheritdoc cref="Build(IEnumerable{KeyValuePair{int, string}}, SearchTokenization, IProgress{float}?)"
    ///     path="/*[not(self::summary)]"/>
    public static IndexSnapshot Build(
        IEnumerable<KeyValuePair<int, IndexedEntry>> entries,
        SearchTokenization tokenization,
        IProgress<float>? progress)
    {
        ArgumentNullException.ThrowIfNull(tokenization);
        return Snapshot(BuildCore(entries, entry => tokenization.FoldIndexText(entry.SearchText), static entry => entry.SortText, static entry => entry.Facets, tokenization, progress), tokenization);
    }

    // Entries whose SearchText is already folded with tokenization (SearchTokenization.FoldEntry).
    internal static IndexSnapshot BuildFolded(
        IEnumerable<KeyValuePair<int, IndexedEntry>> entries,
        SearchTokenization tokenization,
        IProgress<float>? progress = null)
    {
        return Snapshot(BuildFoldedSegment(entries, static entry => entry, tokenization, progress), tokenization);
    }

    // A segment from entries that hold a folded IndexedEntry (entryOf); its documents are numbered from 0 in the order
    // of the entries (IndexSegment). No entries give IndexSegment.Empty.
    internal static IndexSegment BuildFoldedSegment<TEntry>(
        IEnumerable<KeyValuePair<int, TEntry>> entries,
        Func<TEntry, IndexedEntry> entryOf,
        SearchTokenization tokenization,
        IProgress<float>? progress = null)
    {
        return BuildCore(entries, entry => entryOf(entry).SearchText, entry => entryOf(entry).SortText, entry => entryOf(entry).Facets, tokenization, progress);
    }

    // The largest starting size of the token dictionary of a build (IndexLimits has the limits of an index).
    private const int MaxInitialVocabulary = 1 << 20;

    private static IndexSnapshot Snapshot(IndexSegment segment, SearchTokenization tokenization)
        => segment.DocumentCount == 0 ? IndexSnapshot.EmptyFor(tokenization) : new IndexSnapshot([segment], [null], tokenization);

    // getSearchText returns the folded search text of an entry. The documents are numbered from 0, in the order of
    // entries.
    private static IndexSegment BuildCore<TEntry>(
        IEnumerable<KeyValuePair<int, TEntry>> entries,
        Func<TEntry, string> getSearchText,
        Func<TEntry, string> getSortText,
        Func<TEntry, FacetValues?> getFacets,
        SearchTokenization tokenization,
        IProgress<float>? progress)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(tokenization);
        var indexSeparators = tokenization.IndexSeparatorValues;
        int entryCount = entries.TryGetNonEnumeratedCount(out int count) ? count : 0;
        var stringPool = new WordStringPool();
        IndexLimits.CheckDocuments(entryCount);
        // The tokens are far fewer than the documents, so the dictionary starts small and grows instead of reserving an entry per document.
        Dictionary<string, List<int>> invertedIndex = [with(Math.Min(entryCount, MaxInitialVocabulary), StringComparer.Ordinal)];
        List<int> recordIds = [with(capacity: entryCount)];
        List<string> sortTexts = [with(capacity: entryCount)];
        HashSet<string> uniqueWords = [with(StringComparer.Ordinal)];
        HashSet<string> facetKeys = [with(StringComparer.Ordinal)];
        List<PendingFacetValue> pendingFacetValues = [];
        Dictionary<string, long[]> directFacetColumns = [with(StringComparer.Ordinal)];

        // A dictionary cannot hold an id twice; any other sequence is checked.
        HashSet<int>? seenIds = entries is IDictionary<int, TEntry> or IReadOnlyDictionary<int, TEntry>
            ? null
            : entryCount > 0 ? new HashSet<int>(entryCount) : [];

        long totalWordsLength = 0;
        int totalSize = entryCount;
        int documentIndex = 0;
        var reporter = new PercentReporter(progress);

        foreach (var (key, entry) in entries)
        {
            if (entry is null)
                throw IndexedEntry.NullElement(key, nameof(entries));

            if (seenIds is not null && !seenIds.Add(key))
                throw new ArgumentException($"The id {key} occurs more than once. Each id must name one document.", nameof(entries));

            if (documentIndex == IndexLimits.MaxDocumentsPerSegment)
                IndexLimits.CheckDocuments(documentIndex + 1L);

            recordIds.Add(key);
            sortTexts.Add(getSortText(entry));

            // BuildWordState is a mutable struct passed by ref so the callback
            // can accumulate running totals (TotalWordsLength)
            // without boxing or heap allocation.
            var buildState = new BuildWordState(
                documentIndex,
                stringPool,
                invertedIndex,
                totalWordsLength);

            TextNormalizer.ForEachUniqueWord(
                getSearchText(entry),
                uniqueWords,
                indexSeparators,
                ref buildState,
                static (ref BuildWordState state, string word) =>
                {
                    word = state.StringPool.Canonicalize(word);
                    ref var docIds = ref CollectionsMarshal.GetValueRefOrAddDefault(state.InvertedIndex, word, out bool exists);
                    if (!exists)
                    {
                        docIds = [state.DocumentOrdinal];
                        state.TotalWordsLength += word.Length;
                    }
                    else
                    {
                        docIds!.Add(state.DocumentOrdinal);
                    }

                });

            totalWordsLength = buildState.TotalWordsLength;

            FacetValues? facets = getFacets(entry);
            if (facets is not null && !facets.IsEmpty)
            {
                for (int f = 0; f < facets.Count; f++)
                {
                    string facetName = facets.NameAt(f);
                    if (entryCount > 0)
                    {
                        // Count known up front: write straight into the column (no pending list).
                        ref long[]? column = ref CollectionsMarshal.GetValueRefOrAddDefault(directFacetColumns, facetName, out _);
                        column ??= new long[entryCount];
                        if (documentIndex < column.Length)
                        {
                            column[documentIndex] = facets.ValueAt(f);
                            continue;
                        }
                    }

                    facetKeys.Add(facetName);
                    pendingFacetValues.Add(new(documentIndex, facetName, facets.ValueAt(f)));
                }
            }

            if (totalSize > 0)
                reporter.Report(Math.Min(50.0f, (float)documentIndex / totalSize * 50.0f));
            documentIndex++;
        }

        if (recordIds.Count == 0)
        {
            reporter.Complete();
            return IndexSegment.Empty;
        }

        reporter.Report(50.0f);

        var segment = Pack(invertedIndex, totalWordsLength, recordIds.ToArray(), [.. sortTexts],
            BuildFacetColumns(recordIds.Count, facetKeys, pendingFacetValues, directFacetColumns), PostingEncoding.Auto, ref reporter);

        reporter.Complete();
        return segment;
    }

    // Phases 2 and 3: sorts the tokens by descending length and packs tokens and posting lists into the flat arrays of
    // a segment (IndexSegment, Data layout). The posting lists hold local ordinals, ascending. Shared by a build from
    // entries and a merge of segments (SegmentMerger).
    internal static IndexSegment Pack(
        Dictionary<string, List<int>> invertedIndex,
        long totalWordsLength,
        int[] recordIds,
        string[] sortTexts,
        Dictionary<string, long[]> facetColumns,
        PostingEncoding encoding = PostingEncoding.Auto)
    {
        var reporter = new PercentReporter(null);
        return Pack(invertedIndex, totalWordsLength, recordIds, sortTexts, facetColumns, encoding, ref reporter);
    }

    private static IndexSegment Pack(
        Dictionary<string, List<int>> invertedIndex,
        long totalWordsLength,
        int[] recordIds,
        string[] sortTexts,
        Dictionary<string, long[]> facetColumns,
        PostingEncoding encoding,
        ref PercentReporter reporter)
    {
        List<WordDescription> wordDescriptions = [with(capacity: invertedIndex.Count)];
        foreach (var (word, docIds) in invertedIndex)
            wordDescriptions.Add(new(word, docIds));

        // Phase 2: sort descending by token length (IndexSegment, Data layout).
        CollectionsMarshal.AsSpan(wordDescriptions).Sort(static (a, b) => b.Length.CompareTo(a.Length));

        var wordsArray = new char[IndexLimits.CheckArrayLength(totalWordsLength, "token characters")];
        var postingCounts = new int[wordDescriptions.Count];
        var wordLengths = new int[wordDescriptions.Count];
        var wordEnds = new int[wordDescriptions.Count];
        var postingOffsets = new int[wordDescriptions.Count];
        Dictionary<string, WordPostings> exactPostings = [with(wordDescriptions.Count, StringComparer.Ordinal)];

        // Phase 3: pack into flat arrays. The lists are planned first, which sizes the two posting arrays.
        var wordsSpan = wordsArray.AsSpan();
        var wordDescSpan = CollectionsMarshal.AsSpan(wordDescriptions);
        long planBytes = 0;
        long planWords = 0;
        for (int i = 0; i < wordDescSpan.Length; i++)
        {
            var plan = PostingEncoder.PlanList(CollectionsMarshal.AsSpan(wordDescSpan[i].DocumentIds), encoding, planBytes, planWords);
            postingOffsets[i] = plan.Start;
            planBytes += plan.Bytes;
            planWords += plan.Words;
        }

        // The packed blocks end with the padding that PostingList needs; every other byte is written.
        var postingBytes = GC.AllocateUninitializedArray<byte>(planBytes == 0 ? 0 : (int)planBytes + PostingEncoder.Padding);
        postingBytes.AsSpan((int)planBytes).Clear();
        var postingBitmaps = new ulong[(int)planWords];

        int wordsOffset = 0;

        for (int i = 0; i < wordDescSpan.Length; i++)
        {
            ref readonly var item = ref wordDescSpan[i];
            var word = item.Word;
            var docIds = item.DocumentIds;

            word.AsSpan().CopyTo(wordsSpan[wordsOffset..]);

            postingCounts[i] = docIds.Count;
            exactPostings[word] = new(postingOffsets[i], docIds.Count);
            PostingEncoder.Write(CollectionsMarshal.AsSpan(docIds), postingOffsets[i], postingBytes, postingBitmaps);

            wordsOffset += word.Length;
            wordLengths[i] = word.Length;
            wordEnds[i] = wordsOffset;

            reporter.Report(50.0f + ((float)i / wordDescSpan.Length * 50.0f));
        }

        return new IndexSegment(
            recordIds: recordIds,
            exactPostings: exactPostings,
            wordsArray: wordsArray,
            postingBytes: postingBytes,
            postingBitmaps: postingBitmaps,
            postingOffsets: postingOffsets,
            wordEnds: wordEnds,
            wordLengths: wordLengths,
            postingCounts: postingCounts,
            sortTexts: sortTexts,
            facetColumns: facetColumns);
    }


    // Passes a percentage on only when it reaches the next whole percent, so the number of reports does not grow
    // with the number of entries or tokens.
    internal struct PercentReporter(IProgress<float>? progress)
    {
        private int _nextWholePercent;

        public void Report(float percent)
        {
            if (progress is null || percent < _nextWholePercent)
                return;

            progress.Report(percent);
            _nextWholePercent = (int)percent + 1;
        }

        public readonly void Complete() => progress?.Report(100.0f);
    }

    private static Dictionary<string, long[]> BuildFacetColumns(
        int documentCount,
        HashSet<string> facetKeys,
        List<PendingFacetValue> pendingFacetValues,
        Dictionary<string, long[]> directFacetColumns)
    {
        if (facetKeys.Count == 0 && directFacetColumns.Count == 0)
            return [];

        Dictionary<string, long[]> facetColumns = [with(facetKeys.Count + directFacetColumns.Count, StringComparer.Ordinal)];
        foreach (var (facetName, column) in directFacetColumns)
        {
            var sized = column;
            if (sized.Length != documentCount)
                Array.Resize(ref sized, documentCount); // the enumerated count differed from the reported count
            facetColumns[facetName] = sized;
        }

        foreach (string facetName in facetKeys)
        {
            if (!facetColumns.ContainsKey(facetName))
                facetColumns[facetName] = new long[documentCount];
        }

        foreach (var pending in CollectionsMarshal.AsSpan(pendingFacetValues))
            facetColumns[pending.FacetName][pending.DocumentIndex] = pending.Value;

        return facetColumns;
    }

    private readonly record struct PendingFacetValue(int DocumentIndex, string FacetName, long Value);

    private readonly struct WordDescription(string word, List<int> documentIds)
    {
        public string Word { get; } = word;
        public List<int> DocumentIds { get; } = documentIds;
        public int Length { get; } = word.Length;
    }

    private struct BuildWordState(
        int documentOrdinal,
        WordStringPool stringPool,
        Dictionary<string, List<int>> invertedIndex,
        long totalWordsLength)
    {
        public int DocumentOrdinal { get; } = documentOrdinal;
        public WordStringPool StringPool { get; } = stringPool;
        public Dictionary<string, List<int>> InvertedIndex { get; } = invertedIndex;
        public long TotalWordsLength { get; set; } = totalWordsLength;
    }
}
