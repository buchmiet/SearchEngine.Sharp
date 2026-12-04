using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SearchEngine.Snapshots;

// Writes an IndexSnapshot as a snapshot file (SnapshotFormat, Data layout).
//
// ── Cost ──
// The arrays of the segments are written as they are, in chunks of SnapshotFormat.ChunkBytes through one rented
// buffer; the writer allocates the small section payloads, the run lengths of the tokens, the dead words of a segment
// that has dead documents (one bit per document) and nothing proportional to the arrays otherwise. The checksum is
// computed on the buffer after the copy, while it is in cache.
//
// ── Atomicity ──
// A write that fails (the stream throws, or the call is cancelled) leaves a partial file on the stream; the caller
// decides where the file goes and writes to a temporary file first if it needs all or nothing.
internal static class SnapshotWriter
{
    internal static async ValueTask WriteAsync<TIo>(IndexSnapshot snapshot, Stream stream, CancellationToken cancellationToken)
        where TIo : ISnapshotIo
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("Snapshot files are little-endian and can be written and read only on a little-endian processor.");

        var buffer = ArrayPool<byte>.Shared.Rent(SnapshotFormat.ChunkBytes);
        try
        {
            var writer = new SectionWriter<TIo>(stream, buffer, cancellationToken);
            await writer.WriteHeaderAsync().ConfigureAwait(false);
            await writer.WriteSectionAsync(SnapshotFormat.Meta, MetaPayload(snapshot)).ConfigureAwait(false);
            for (int s = 0; s < snapshot.Segments.Length; s++)
                await WriteSegmentAsync(writer, snapshot.Segments[s], snapshot.Dead[s]).ConfigureAwait(false);

            await writer.WriteSectionAsync(SnapshotFormat.End, EndPayload(snapshot, writer.FileChecksum)).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ReadOnlyMemory<byte> MetaPayload(IndexSnapshot snapshot)
    {
        var tokenization = snapshot.Tokenization;
        var payload = new ArrayBufferWriter<byte>(64);
        WriteU32(payload, 0); // flags, none defined
        WriteU32(payload, (uint)tokenization.UnicodeMatching);
        WriteU32(payload, (uint)snapshot.Segments.Length);
        WriteU32(payload, (uint)snapshot.DocumentCount);
        WriteText(payload, tokenization.IndexSeparators);
        WriteText(payload, tokenization.QuerySeparators);
        WriteText(payload, SnapshotFormat.WriterVersion);
        return payload.WrittenMemory;
    }

    private static ReadOnlyMemory<byte> EndPayload(IndexSnapshot snapshot, uint fileChecksum)
    {
        var payload = new ArrayBufferWriter<byte>(8);
        WriteU32(payload, (uint)snapshot.Segments.Length);
        WriteU32(payload, fileChecksum);
        return payload.WrittenMemory;
    }

    private static ReadOnlyMemory<byte> SegmentHeader(IndexSegment segment, int tokenRuns, DeadSet? dead)
    {
        var payload = new ArrayBufferWriter<byte>(SegmentHeaderBytes);
        WriteU32(payload, (uint)segment.DocumentCount);
        WriteU32(payload, (uint)segment.WordCount);
        WriteU32(payload, (uint)segment.WordsArray.Length);
        WriteU32(payload, (uint)tokenRuns);
        WriteU32(payload, (uint)segment.PostingBytes.Length);
        WriteU32(payload, (uint)segment.PostingBitmaps.Length);
        WriteU32(payload, (uint)segment.SortTexts.Chars.Length);
        WriteU32(payload, (uint)segment.FacetColumns.Count);
        WriteU32(payload, (uint)(dead?.Count ?? 0));
        return payload.WrittenMemory;
    }

    private static ReadOnlyMemory<byte> FacetPrefix(string name)
    {
        var payload = new ArrayBufferWriter<byte>(4 + 2 * name.Length);
        WriteText(payload, name);
        return payload.WrittenMemory;
    }

    private static void WriteU32(ArrayBufferWriter<byte> payload, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(payload.GetSpan(4), value);
        payload.Advance(4);
    }

    // The length in characters, then the characters.
    private static void WriteText(ArrayBufferWriter<byte> payload, string text)
    {
        WriteU32(payload, (uint)text.Length);
        MemoryMarshal.AsBytes(text.AsSpan()).CopyTo(payload.GetSpan(2 * text.Length));
        payload.Advance(2 * text.Length);
    }

    private static async ValueTask WriteSegmentAsync<TIo>(SectionWriter<TIo> writer, IndexSegment segment, DeadSet? dead)
        where TIo : ISnapshotIo
    {
        int documents = segment.DocumentCount;
        var runs = TokenRuns(segment.WordLengths);
        await writer.WriteSectionAsync(SnapshotFormat.Segment, SegmentHeader(segment, runs.Length / 2, dead)).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.RecordIds, segment.RecordIds).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.TokenRuns, runs).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.TokenChars, segment.WordsArray).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.PostingCounts, segment.PostingCounts).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.PostingOffsets, segment.PostingOffsets).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.PostingBytes, segment.PostingBytes).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.PostingBitmaps, segment.PostingBitmaps).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.SortStarts, segment.SortTexts.Starts).ConfigureAwait(false);
        await writer.WriteSectionAsync(SnapshotFormat.SortChars, segment.SortTexts.Chars).ConfigureAwait(false);

        // Facets in name order, so the same snapshot always gives the same bytes.
        var names = segment.FacetColumns.Keys.ToArray();
        Array.Sort(names, StringComparer.Ordinal);
        foreach (string name in names)
        {
            await writer.WriteSectionAsync(SnapshotFormat.Facet, FacetPrefix(name), segment.FacetColumns[name]).ConfigureAwait(false);
        }

        if (dead is not null)
            await writer.WriteSectionAsync(SnapshotFormat.Dead, DeadWords(dead, documents)).ConfigureAwait(false);
    }

    internal const int SegmentHeaderBytes = 9 * 4;

    // (length, count) pairs of the token lengths, which descend (IndexSegment, Data layout).
    private static uint[] TokenRuns(int[] lengths)
    {
        var runs = new List<uint>();
        for (int i = 0; i < lengths.Length;)
        {
            int end = i + 1;
            while (end < lengths.Length && lengths[end] == lengths[i])
                end++;

            runs.Add((uint)lengths[i]);
            runs.Add((uint)(end - i));
            i = end;
        }

        return [.. runs];
    }

    private static ulong[] DeadWords(DeadSet dead, int documents)
    {
        var words = new ulong[(documents + 63) >> 6];
        for (int c = 0; c < dead.ChunkCount; c++)
        {
            if (dead.ChunkAt(c) is { } chunk)
                chunk.AsSpan(0, Math.Min(DeadSet.ChunkWords, words.Length - c * DeadSet.ChunkWords)).CopyTo(words.AsSpan(c * DeadSet.ChunkWords));
        }

        return words;
    }

    // Writes the framing of sections and keeps the checksum of the checksums.
    private sealed class SectionWriter<TIo>(Stream stream, byte[] buffer, CancellationToken cancellationToken)
        where TIo : ISnapshotIo
    {
        internal uint FileChecksum { get; private set; }

        internal async ValueTask WriteHeaderAsync()
        {
            SnapshotFormat.Magic.CopyTo(buffer);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), SnapshotFormat.Version);
            await TIo.WriteAsync(stream, buffer.AsMemory(0, SnapshotFormat.HeaderBytes), cancellationToken).ConfigureAwait(false);
        }

        // One section whose payload is the bytes.
        internal ValueTask WriteSectionAsync(uint tag, ReadOnlyMemory<byte> payload)
            => WriteSectionAsync(tag, payload, Array.Empty<byte>());

        // One section whose payload is the bytes of the array.
        internal ValueTask WriteSectionAsync<T>(uint tag, T[] array) where T : unmanaged
            => WriteSectionAsync(tag, ReadOnlyMemory<byte>.Empty, array);

        // One section whose payload is prefix followed by the bytes of the array.
        internal async ValueTask WriteSectionAsync<T>(uint tag, ReadOnlyMemory<byte> prefix, T[] array) where T : unmanaged
        {
            long length = (long)prefix.Length + (long)array.Length * Unsafe.SizeOf<T>();
            var frame = buffer.AsMemory(0, 12);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.Span, tag);
            BinaryPrimitives.WriteUInt64LittleEndian(frame.Span[4..], (ulong)length);
            uint checksum = Crc32C.Append(0, frame.Span);
            await TIo.WriteAsync(stream, frame, cancellationToken).ConfigureAwait(false);

            if (!prefix.IsEmpty)
            {
                checksum = Crc32C.Append(checksum, prefix.Span);
                await TIo.WriteAsync(stream, prefix, cancellationToken).ConfigureAwait(false);
            }

            checksum = await WritePayloadAsync(array, checksum).ConfigureAwait(false);

            BinaryPrimitives.WriteUInt32LittleEndian(buffer, checksum);
            await TIo.WriteAsync(stream, buffer.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
            FileChecksum = Crc32C.Append(FileChecksum, buffer.AsSpan(0, 4));
        }

        private async ValueTask<uint> WritePayloadAsync<T>(T[] array, uint checksum) where T : unmanaged
        {
            int size = Unsafe.SizeOf<T>();
            int perChunk = SnapshotFormat.ChunkBytes / size;
            for (int done = 0; done < array.Length; done += perChunk)
            {
                int count = Math.Min(perChunk, array.Length - done);
                int bytes = CopyToBuffer(array, done, count);
                checksum = Crc32C.Append(checksum, buffer.AsSpan(0, bytes));
                await TIo.WriteAsync(stream, buffer.AsMemory(0, bytes), cancellationToken).ConfigureAwait(false);
            }

            return checksum;
        }

        private int CopyToBuffer<T>(T[] array, int start, int count) where T : unmanaged
        {
            MemoryMarshal.AsBytes(array.AsSpan(start, count)).CopyTo(buffer);
            return count * Unsafe.SizeOf<T>();
        }
    }
}
