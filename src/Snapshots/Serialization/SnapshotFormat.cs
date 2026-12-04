using System.Buffers.Binary;
using System.Text;

namespace SearchEngine.Snapshots;

// The constants of the snapshot file and the two ways to move bytes (docs/serialization.md describes the file for
// users; this comment is for the code that reads and writes it).
//
// ── Data layout ──
// A file is a header, sections and a trailer, all integers little-endian:
//
//   header   : Magic (8 bytes), FormatVersion (u32)
//   section  : tag (u32, four ASCII characters), payload length (u64), payload, CRC-32C (u32)
//
// The checksum covers the tag, the length and the payload. The sections follow in a fixed order (META, then for each
// segment SEGM and its arrays, then END), so a reader knows the tag and, from the counts it has read, the exact length
// of every section before it allocates anything. The trailer holds the segment count and a checksum of the checksums
// of all sections before it, which catches a section that was dropped or exchanged for one of another file.
//
// ── Invariants ──
// Everything that a segment can derive from other fields is not stored: the token end offsets (prefix sums of the
// lengths), the token lookup table, the id table, and the lazy structures of IndexSegment. A token's length is stored
// as runs of equal length because the tokens are sorted by descending length.
internal static class SnapshotFormat
{
    internal const int Version = 1;

    // The first byte is not ASCII and the line break pair and the substitute character catch a transfer that changed
    // line endings or treated the file as text, as in the PNG signature.
    internal static ReadOnlySpan<byte> Magic => [0x89, (byte)'S', (byte)'E', (byte)'S', (byte)'N', 0x0D, 0x0A, 0x1A];

    internal const int HeaderBytes = 8 + 4;

    // Bytes of a section around its payload: tag and length before, checksum after.
    internal const int SectionFrameBytes = 4 + 8 + 4;

    // Bytes moved per read or write call: a multiple of 8, so every element size divides it.
    internal const int ChunkBytes = 256 * 1024;

    // An array whose size the stream cannot confirm grows by doubling from this many bytes instead of being allocated
    // at the declared size (SnapshotReader, Cost).
    internal const int FirstGrowthBytes = 1 << 20;

    // The largest META and SEGM payloads and the longest separator, version or facet name text, in characters.
    internal const int MaxSmallSectionBytes = 1 << 20;
    internal const int MaxTextChars = 1 << 16;

    // A segment carries at most this many facet columns.
    internal const int MaxFacets = 1 << 20;

    internal static readonly uint Meta = Tag("META");
    internal static readonly uint Segment = Tag("SEGM");
    internal static readonly uint RecordIds = Tag("RIDS");
    internal static readonly uint TokenRuns = Tag("WRUN");
    internal static readonly uint TokenChars = Tag("WCHR");
    internal static readonly uint PostingCounts = Tag("PCNT");
    internal static readonly uint PostingOffsets = Tag("POFF");
    internal static readonly uint PostingBytes = Tag("PBYT");
    internal static readonly uint PostingBitmaps = Tag("PBMP");
    internal static readonly uint SortStarts = Tag("TSTR");
    internal static readonly uint SortChars = Tag("TCHR");
    internal static readonly uint Facet = Tag("FACT");
    internal static readonly uint Dead = Tag("DEAD");
    internal static readonly uint End = Tag("END!");

    internal static uint Tag(string name) => BinaryPrimitives.ReadUInt32LittleEndian(Encoding.ASCII.GetBytes(name));

    internal static string TagName(uint tag)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, tag);
        foreach (byte b in bytes)
        {
            if (b is < 0x21 or > 0x7E)
                return "0x" + tag.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
        }

        return Encoding.ASCII.GetString(bytes);
    }

    // The writer version stored in META, for people who open the file; the reader does not act on it.
    internal static string WriterVersion
        => typeof(SnapshotFormat).Assembly.GetName().Version?.ToString(3) ?? "unknown";
}

// How the reader and the writer reach the stream. The code of both is written once, as async methods generic over
// this interface: SyncIo completes every call before it returns, so the synchronous entry points run the async code
// to its end without ever waiting, and AsyncIo awaits the stream.
internal interface ISnapshotIo
{
    static abstract ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);

    // Fills bytes completely or throws EndOfStreamException.
    static abstract ValueTask ReadExactAsync(Stream stream, Memory<byte> bytes, CancellationToken cancellationToken);
}

internal readonly struct SyncIo : ISnapshotIo
{
    public static ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        stream.Write(bytes.Span);
        return ValueTask.CompletedTask;
    }

    public static ValueTask ReadExactAsync(Stream stream, Memory<byte> bytes, CancellationToken cancellationToken)
    {
        stream.ReadExactly(bytes.Span);
        return ValueTask.CompletedTask;
    }
}

internal readonly struct AsyncIo : ISnapshotIo
{
    public static ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        => stream.WriteAsync(bytes, cancellationToken);

    public static ValueTask ReadExactAsync(Stream stream, Memory<byte> bytes, CancellationToken cancellationToken)
        => stream.ReadExactlyAsync(bytes, cancellationToken);
}
