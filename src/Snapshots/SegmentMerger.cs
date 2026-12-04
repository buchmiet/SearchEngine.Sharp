using System.Runtime.InteropServices;
using SearchEngine.Index;

namespace SearchEngine.Snapshots;

// Merges adjacent segments into one without reading the original texts: the posting lists of the inputs are decoded,
// concatenated token by token, the dead documents are dropped, the remaining documents are renumbered and each merged
// list is encoded again (PostingEncoder).
//
// ── Cost ──
// Linear in the total number of postings and distinct tokens of the inputs, plus one pass over their per-document
// arrays. No text is tokenized again. The merge holds no string and no list per token: the tokens are matched in a table
// over the input token arrays and the lists are decoded into one reused buffer, twice (once to plan the encoded
// payload, once to write it; a list of one document is written by the plan alone). IndexUpdater runs a merge on a background thread, off the write path.
//
// ── Order ──
// The documents keep the order of the inputs and, inside an input, their own order, so a merge never changes the
// relative order of two documents (SearchSortMode.SnapshotOrder). Every posting list stays ascending because the
// local ordinals of a later input all lie above those of an earlier one.
internal static class SegmentMerger
{
    // inputs in snapshot order; dead[i] holds the dead documents of inputs[i] at the time the merge starts, or is null.
    // Returns IndexSegment.Empty when every document is dead.
    internal static IndexSegment Merge(IReadOnlyList<IndexSegment> inputs, IReadOnlyList<DeadSet?> dead, PostingEncoding encoding = PostingEncoding.Auto)
    {
        // remap[i][local] = the ordinal in the merged segment, or -1 for a dead document.
        // The remaps are scratch: rented, so a large merge does not add arrays of the size of its inputs to the large
        // object heap, whose growth triggers full collections.
        var remaps = new int[inputs.Count][];
        try
        {
            return MergeRemapped(inputs, dead, remaps, encoding);
        }
        finally
        {
            foreach (var remap in remaps)
            {
                if (remap is not null)
                    Scratch.Return(remap);
            }
        }
    }

    // remaps[i] is filled here and returned by the caller.
    private static IndexSegment MergeRemapped(IReadOnlyList<IndexSegment> inputs, IReadOnlyList<DeadSet?> dead, int[][] remaps, PostingEncoding encoding)
    {
        long liveCount = 0;
        for (int i = 0; i < inputs.Count; i++)
        {
            var segment = inputs[i];
            var remap = remaps[i] = Scratch.Rent<int>(segment.DocumentCount);
            var deadSet = dead[i];
            for (int local = 0; local < segment.DocumentCount; local++)
                remap[local] = deadSet is not null && deadSet.Contains(local) ? -1 : (int)liveCount++;
            IndexLimits.CheckDocuments(liveCount);
        }

        int liveTotal = (int)liveCount;

        if (liveTotal == 0)
            return IndexSegment.Empty;

        var recordIds = new int[liveTotal];
        // The remaps number the live documents in input order, so the texts are appended in the order of their new
        // ordinals.
        long sortChars = 0;
        for (int i = 0; i < inputs.Count; i++)
        {
            for (int local = 0; local < inputs[i].DocumentCount; local++)
            {
                if (remaps[i][local] >= 0)
                    sortChars += inputs[i].SortTexts[local].Length;
            }
        }

        var sortTexts = new PackedTexts.Builder(liveTotal, checked((int)sortChars));
        Dictionary<string, long[]> facetColumns = [with(StringComparer.Ordinal)];
        for (int i = 0; i < inputs.Count; i++)
        {
            var segment = inputs[i];
            var remap = remaps[i];
            for (int local = 0; local < segment.DocumentCount; local++)
            {
                int to = remap[local];
                if (to < 0)
                    continue;

                recordIds[to] = segment.RecordIds[local];
                sortTexts.Add(segment.SortTexts[local]);
            }

            foreach (var (facet, column) in segment.FacetColumns)
            {
                ref long[]? merged = ref CollectionsMarshal.GetValueRefOrAddDefault(facetColumns, facet, out _);
                merged ??= new long[liveTotal]; // a document without a value for a facet has the value 0
                for (int local = 0; local < segment.DocumentCount; local++)
                {
                    if (remap[local] >= 0)
                        merged[remap[local]] = column[local];
                }
            }
        }

        var (wordsArray, wordEnds, wordLengths, postingBytes, postingBitmaps, postingOffsets, postingCounts) = MergeWords(inputs, remaps, encoding);
        var mergedSegment = new IndexSegment(
            recordIds: recordIds,
            wordsArray: wordsArray,
            postingBytes: postingBytes,
            postingBitmaps: postingBitmaps,
            postingOffsets: postingOffsets,
            wordEnds: wordEnds,
            wordLengths: wordLengths,
            postingCounts: postingCounts,
            sortTexts: sortTexts.Build(),
            facetColumns: facetColumns);
        _ = mergedSegment.Ids; // the updater probes it on the next change of an id: build it here, off the write path
        return mergedSegment;
    }

    // The tokens and posting lists of the merged segment, in the layout of IndexSegment (Data layout there): the
    // tokens with at least one live document, longest first (equal lengths in order of first occurrence), each with the
    // live postings of the inputs renumbered, concatenated in input order and encoded.
    //
    // Pass 1 gives each distinct token of the inputs a merged id through an open-addressing table whose entries name
    // the first input slice that holds the token (no string, no list per token), counts its live postings and chains
    // the occurrences of one token through the inputs. A counting sort by length ranks the merged ids. Pass 2 gathers
    // the live ordinals of each token, in rank order, and plans their encoding; pass 3 gathers them again and writes
    // them into the payload arrays that the plans sized.
    private static (char[] Words, int[] Ends, int[] Lengths, byte[] Bytes, ulong[] Bitmaps, int[] Offsets, int[] Counts) MergeWords(
        IReadOnlyList<IndexSegment> inputs,
        int[][] remaps,
        PostingEncoding encoding)
    {
        int inputWords = 0;
        foreach (var segment in inputs)
            inputWords += segment.WordCount;

        int tableSize = 4;
        while (tableSize < inputWords * 2)
            tableSize <<= 1;

        // bases[i]: index of the first token of input i in the numbering of all input tokens.
        var bases = new int[inputs.Count + 1];
        for (int i = 0; i < inputs.Count; i++)
            bases[i + 1] = bases[i] + inputs[i].WordCount;

        long[] table = Scratch.Rent<long>(tableSize);
        int[] mergedOf = Scratch.Rent<int>(inputWords); // per input word: its merged id, or -1
        int[] nextOccurrence = Scratch.Rent<int>(inputWords); // per input word: the next input word of the same merged id, or -1
        int[] firstInput = Scratch.Rent<int>(inputWords); // per merged id: the input and token index of its first occurrence
        int[] firstWord = Scratch.Rent<int>(inputWords);
        int[] lastOccurrence = Scratch.Rent<int>(inputWords); // per merged id: its last input word so far
        int[] mergedCount = Scratch.Rent<int>(inputWords); // per merged id: live postings
        try
        {
            Array.Clear(table, 0, tableSize);
            int mask = tableSize - 1;
            int distinct = 0;
            int maxLength = 0;
            int maxCount = 0;
            for (int i = 0; i < inputs.Count; i++)
            {
                var segment = inputs[i];
                var remap = remaps[i];
                bool anyDead = false;
                for (int local = 0; local < remap.Length && !anyDead; local++)
                    anyDead = remap[local] < 0;

                for (int w = 0; w < segment.WordCount; w++)
                {
                    int live = segment.PostingCounts[w];
                    if (anyDead)
                    {
                        live = 0;
                        foreach (int local in segment.PostingsAt(w))
                        {
                            if (remap[local] >= 0)
                                live++;
                        }
                    }

                    int global = bases[i] + w;
                    nextOccurrence[global] = -1;
                    if (live == 0)
                    {
                        mergedOf[global] = -1; // a token whose documents are all dead leaves no entry
                        continue;
                    }

                    var word = segment.WordAt(w);
                    int hash = WordLookup.Hash(word);
                    int slot = hash & mask;
                    int merged;
                    while (true)
                    {
                        long entry = table[slot];
                        if (entry == 0)
                        {
                            merged = distinct++;
                            table[slot] = ((long)hash << 32) | (uint)(merged + 1);
                            firstInput[merged] = i;
                            firstWord[merged] = w;
                            lastOccurrence[merged] = global;
                            mergedCount[merged] = 0;
                            maxLength = Math.Max(maxLength, word.Length);
                            break;
                        }

                        if ((int)(entry >> 32) == hash)
                        {
                            int candidate = (int)entry - 1;
                            if (inputs[firstInput[candidate]].WordAt(firstWord[candidate]).SequenceEqual(word))
                            {
                                merged = candidate;
                                nextOccurrence[lastOccurrence[merged]] = global;
                                lastOccurrence[merged] = global;
                                break;
                            }
                        }

                        slot = (slot + 1) & mask;
                    }

                    mergedOf[global] = merged;
                    mergedCount[merged] += live;
                    maxCount = Math.Max(maxCount, mergedCount[merged]);
                }
            }

            // Rank by length, longest first; a counting sort keeps the order of the merged ids within one length.
            int[] lengthStart = Scratch.Rent<int>(maxLength + 2);
            int[] byRank = Scratch.Rent<int>(Math.Max(distinct, 1)); // byRank[r]: the merged id of rank r
            int[] gathered = Scratch.Rent<int>(Math.Max(maxCount, 1));
            try
            {
                Array.Clear(lengthStart, 0, maxLength + 2);
                for (int m = 0; m < distinct; m++)
                    lengthStart[maxLength - inputs[firstInput[m]].WordLengths[firstWord[m]] + 1]++;
                for (int l = 1; l < maxLength + 2; l++)
                    lengthStart[l] += lengthStart[l - 1];

                var wordLengths = new int[distinct];
                var wordEnds = new int[distinct];
                var postingCounts = new int[distinct];
                var postingOffsets = new int[distinct];
                long totalWordsLength = 0;
                for (int m = 0; m < distinct; m++)
                {
                    int length = inputs[firstInput[m]].WordLengths[firstWord[m]];
                    int r = lengthStart[maxLength - length]++;
                    byRank[r] = m;
                    wordLengths[r] = length;
                    postingCounts[r] = mergedCount[m];
                    totalWordsLength += length;
                }

                var wordsArray = new char[IndexLimits.CheckArrayLength(totalWordsLength, "token characters")];
                int wordsAt = 0;
                for (int r = 0; r < distinct; r++)
                {
                    int m = byRank[r];
                    wordsAt += wordLengths[r];
                    wordEnds[r] = wordsAt;
                    inputs[firstInput[m]].WordAt(firstWord[m]).CopyTo(wordsArray.AsSpan(wordsAt - wordLengths[r]));
                }

                // Pass 2: plan every list, which sizes the payload arrays.
                long planBytes = 0;
                long planWords = 0;
                for (int r = 0; r < distinct; r++)
                {
                    var ordinals = Gather(inputs, remaps, bases, mergedOf, nextOccurrence, firstInput, firstWord, byRank[r], gathered);
                    var plan = PostingEncoder.PlanList(ordinals, encoding, planBytes, planWords);
                    postingOffsets[r] = plan.Start;
                    planBytes += plan.Bytes;
                    planWords += plan.Words;
                }

                // The packed blocks end with the padding that PostingList needs; every other byte is written.
                var postingBytes = GC.AllocateUninitializedArray<byte>(planBytes == 0 ? 0 : (int)planBytes + PostingEncoder.Padding);
                postingBytes.AsSpan((int)planBytes).Clear();
                var postingBitmaps = new ulong[(int)planWords];

                // Pass 3: write; a list of one document is its offset slot and has nothing to write.
                for (int r = 0; r < distinct; r++)
                {
                    if (postingCounts[r] == 1)
                        continue;

                    var ordinals = Gather(inputs, remaps, bases, mergedOf, nextOccurrence, firstInput, firstWord, byRank[r], gathered);
                    PostingEncoder.Write(ordinals, postingOffsets[r], postingBytes, postingBitmaps);
                }

                return (wordsArray, wordEnds, wordLengths, postingBytes, postingBitmaps, postingOffsets, postingCounts);
            }
            finally
            {
                Scratch.Return(lengthStart);
                Scratch.Return(byRank);
                Scratch.Return(gathered);
            }
        }
        finally
        {
            Scratch.Return(table);
            Scratch.Return(mergedOf);
            Scratch.Return(nextOccurrence);
            Scratch.Return(firstInput);
            Scratch.Return(firstWord);
            Scratch.Return(lastOccurrence);
            Scratch.Return(mergedCount);
        }
    }

    // The live postings of one merged token, renumbered, in input order (so ascending), in the reused buffer. The
    // occurrences of the token are chained from its first input word through nextOccurrence.
    private static Span<int> Gather(
        IReadOnlyList<IndexSegment> inputs,
        int[][] remaps,
        int[] bases,
        int[] mergedOf,
        int[] nextOccurrence,
        int[] firstInput,
        int[] firstWord,
        int merged,
        int[] buffer)
    {
        Span<int> block = stackalloc int[PostingEncoder.BlockSize];
        int input = firstInput[merged];
        int global = bases[input] + firstWord[merged];
        int count = 0;
        while (global >= 0)
        {
            while (global >= bases[input + 1])
                input++;

            var remap = remaps[input];
            var postings = inputs[input].PostingsAt(global - bases[input]);
            if (postings.TryGetSingle(out int only))
            {
                int to = remap[only];
                if (to >= 0)
                    buffer[count++] = to;
            }
            else
            {
                var reader = new PostingList.Reader(postings);
                for (int read = reader.Read(block); read > 0; read = reader.Read(block))
                {
                    for (int j = 0; j < read; j++)
                    {
                        int to = remap[block[j]];
                        if (to >= 0)
                            buffer[count++] = to;
                    }
                }
            }

            global = nextOccurrence[global];
        }

        return buffer.AsSpan(0, count);
    }
}
