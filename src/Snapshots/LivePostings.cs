using System.Runtime.InteropServices;
using SearchEngine.Index;

namespace SearchEngine.Snapshots;

// The live documents of one token in a snapshot, as snapshot ordinals in ascending order: the postings of each
// segment that holds the token, shifted by the offset of the segment and without the dead documents. Decoded while it
// is read, without a copy; the segments are visited in snapshot order and each list is ascending, so the whole is
// ascending.
internal readonly struct LivePostings
{
    private readonly IndexSnapshot _snapshot;
    private readonly string _word;

    internal LivePostings(IndexSnapshot snapshot, string word)
    {
        _snapshot = snapshot;
        _word = word;
    }

    internal int Count
    {
        get
        {
            int count = 0;
            var segments = _snapshot.Segments;
            for (int s = 0; s < segments.Length; s++)
            {
                var postings = segments[s].PostingsOf(_word);
                var dead = _snapshot.Dead[s];
                if (dead is null)
                {
                    count += postings.Count;
                    continue;
                }

                foreach (int local in postings)
                {
                    if (!dead.Contains(local))
                        count++;
                }
            }

            return count;
        }
    }

    // An upper bound of Count that does not look at the dead documents.
    internal int UpperBound
    {
        get
        {
            int count = 0;
            var segments = _snapshot.Segments;
            for (int s = 0; s < segments.Length; s++)
            {
                count += segments[s].PostingsOf(_word).Count;
            }

            return count;
        }
    }

    // Appends the record ids of the first live documents, in ascending ordinal order, until results holds limit ids,
    // reading the ids of each segment directly instead of looking up the segment of every ordinal.
    internal void AppendRecordIdsTo(List<int> results, int limit)
    {
        var segments = _snapshot.Segments;
        for (int s = 0; s < segments.Length && results.Count < limit; s++)
        {
            var postings = segments[s].PostingsOf(_word);
            if (postings.Count == 0)
                continue;

            var recordIds = segments[s].RecordIds;
            var dead = _snapshot.Dead[s];
            if (dead is null)
            {
                // The count is known, so the list grows once and the ids are written in place.
                int take = Math.Min(postings.Count, limit - results.Count);
                int written = results.Count;
                CollectionsMarshal.SetCount(results, written + take);
                postings.CopyMapped(recordIds, CollectionsMarshal.AsSpan(results).Slice(written, take));
            }
            else
            {
                foreach (int local in postings)
                {
                    if (results.Count >= limit)
                        break;

                    if (!dead.Contains(local))
                        results.Add(recordIds[local]);
                }
            }
        }
    }

    public Enumerator GetEnumerator() => new(_snapshot, _word);

    internal struct Enumerator
    {
        private readonly IndexSnapshot _snapshot;
        private readonly string _word;
        private int _segment;
        private PostingList.Enumerator _postings;
        private bool _inSegment;
        private int _offset;
        private DeadSet? _dead;

        internal Enumerator(IndexSnapshot snapshot, string word)
        {
            _snapshot = snapshot;
            _word = word;
            _segment = -1;
        }

        public int Current { get; private set; }

        public bool MoveNext()
        {
            while (true)
            {
                while (_inSegment && _postings.MoveNext())
                {
                    int local = _postings.Current;
                    if (_dead is not null && _dead.Contains(local))
                        continue;

                    Current = _offset + local;
                    return true;
                }

                // Next segment that holds the token.
                _inSegment = false;
                var segments = _snapshot.Segments;
                while (++_segment < segments.Length)
                {
                    var list = segments[_segment].PostingsOf(_word);
                    if (list.Count == 0)
                        continue;

                    _postings = list.GetEnumerator();
                    _inSegment = true;
                    _offset = _snapshot.Offsets[_segment];
                    _dead = _snapshot.Dead[_segment];
                    break;
                }

                if (!_inSegment)
                    return false;
            }
        }
    }
}
