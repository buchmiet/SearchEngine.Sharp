namespace SearchEngine.Snapshots;

// Record id → local ordinal of one segment: an open-addressing table of local ordinals (the id is read back from
// RecordIds, so the table stores 4 bytes per slot, at most half full). Immutable once built; ids of a segment are
// unique. The updater probes it to find the live copy of an id that a change removes or replaces.
internal sealed class IdIndex
{
    private readonly int[] _slots; // local ordinal + 1, 0 = empty
    private readonly int[] _recordIds;
    private readonly int _mask;
    private readonly int _shift;

    internal IdIndex(int[] recordIds)
    {
        _recordIds = recordIds;
        int capacity = CapacityFor(recordIds.Length);
        _slots = new int[capacity];
        _mask = capacity - 1;
        _shift = ShiftFor(capacity);
        for (int local = 0; local < recordIds.Length; local++)
        {
            int slot = Hash(recordIds[local], _shift);
            while (_slots[slot] != 0)
            {
                if (_recordIds[_slots[slot] - 1] == recordIds[local])
                    HasDuplicate = true;

                slot = (slot + 1) & _mask;
            }

            _slots[slot] = local + 1;
        }
    }

    // True when an id occurs twice, which a segment never has; a lookup then finds only the first of them (read by the
    // snapshot reader, which rejects such a file).
    internal bool HasDuplicate { get; private set; }

    // The slots for count ids: the smallest power of two, at least 4, that holds them at most half full.
    internal static int CapacityFor(int count)
    {
        IndexLimits.CheckDocuments(count);
        int capacity = 4;
        while (capacity < count * 2)
            capacity <<= 1;

        return capacity;
    }

    internal static int ShiftFor(int capacity) => 32 - System.Numerics.BitOperations.Log2((uint)capacity);

    internal bool TryFind(int recordId, out int local)
    {
        int slot = Hash(recordId, _shift);
        while (true)
        {
            int entry = _slots[slot];
            if (entry == 0)
            {
                local = -1;
                return false;
            }

            if (_recordIds[entry - 1] == recordId)
            {
                local = entry - 1;
                return true;
            }

            slot = (slot + 1) & _mask;
        }
    }

    // Fibonacci hashing: ids are often sequential, which would fill neighbouring slots one after another. The slot is
    // the top log2(capacity) bits of the product (shift = 32 - log2(capacity)), so every slot of the largest table can
    // be a first choice and sequential ids spread evenly.
    internal static int Hash(int id, int shift) => (int)(((uint)id * 2654435761u) >> shift);
}
