using System.Buffers;

namespace SearchEngine.Snapshots;

// Scratch arrays for builds and merges. A request of up to MaxPooled elements is rented from the shared pool, so the
// many small builds and merges of a live index reuse the same few arrays instead of allocating (and, from 85,000
// bytes on, adding to the large object heap). A larger request is a plain allocation: the pool would keep such an
// array (tens of megabytes for an index of a million documents) long after the build that needed it.
internal static class Scratch
{
    internal const int MaxPooled = 1 << 18;

    // The contents are undefined, as with ArrayPool.Rent.
    internal static T[] Rent<T>(int length) => length <= MaxPooled ? ArrayPool<T>.Shared.Rent(length) : new T[length];

    internal static void Return<T>(T[] array)
    {
        if (array.Length <= MaxPooled)
            ArrayPool<T>.Shared.Return(array);
    }
}
