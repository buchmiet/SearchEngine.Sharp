using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using ArmCrc32 = System.Runtime.Intrinsics.Arm.Crc32;

namespace SearchEngine.Snapshots;

// CRC-32C (Castagnoli, reflected polynomial 0x82F63B78), the checksum of every section of a snapshot file
// (SnapshotFormat). The .NET libraries have no CRC in the shared framework, and System.IO.Hashing is a separate
// package, so the library carries its own: the CRC32 instruction of the processor where there is one (x64 SSE4.2,
// Arm64), and a table with eight lookups per eight bytes otherwise. Every path gives the same value.
internal static class Crc32C
{
    private const uint Polynomial = 0x82F63B78;

    // Tables[k * 256 + b]: the CRC of byte b followed by k zero bytes, which lets eight bytes be folded in at once.
    private static readonly uint[] Tables = CreateTables();

    // The checksum of data that follows data already summed to crc (0 for none): Append(Append(0, a), b) equals
    // Append(0, a + b).
    internal static uint Append(uint crc, ReadOnlySpan<byte> data)
    {
        uint state = ~crc;
        if (Sse42.X64.IsSupported)
            state = UpdateX64(state, data);
        else if (ArmCrc32.Arm64.IsSupported)
            state = UpdateArm64(state, data);
        else
            state = UpdateSoftware(state, data);

        return ~state;
    }

    // The table path whatever the processor offers (read by tests, which compare it with Append).
    internal static uint AppendSoftware(uint crc, ReadOnlySpan<byte> data) => ~UpdateSoftware(~crc, data);

    private static uint UpdateX64(uint state, ReadOnlySpan<byte> data)
    {
        ref byte origin = ref MemoryMarshal.GetReference(data);
        ulong wide = state;
        int i = 0;
        for (; i + 8 <= data.Length; i += 8)
            wide = Sse42.X64.Crc32(wide, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, i)));

        state = (uint)wide;
        for (; i < data.Length; i++)
            state = Sse42.Crc32(state, data[i]);

        return state;
    }

    private static uint UpdateArm64(uint state, ReadOnlySpan<byte> data)
    {
        ref byte origin = ref MemoryMarshal.GetReference(data);
        int i = 0;
        for (; i + 8 <= data.Length; i += 8)
            state = ArmCrc32.Arm64.ComputeCrc32C(state, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, i)));

        for (; i < data.Length; i++)
            state = ArmCrc32.ComputeCrc32C(state, data[i]);

        return state;
    }

    private static uint UpdateSoftware(uint state, ReadOnlySpan<byte> data)
    {
        var tables = Tables;
        ref byte origin = ref MemoryMarshal.GetReference(data);
        int i = 0;
        for (; i + 8 <= data.Length; i += 8)
        {
            // Little-endian: the first byte of the eight is the lowest byte of the word.
            ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref origin, i)) ^ state;
            state = tables[7 * 256 + (int)(word & 0xFF)]
                ^ tables[6 * 256 + (int)((word >> 8) & 0xFF)]
                ^ tables[5 * 256 + (int)((word >> 16) & 0xFF)]
                ^ tables[4 * 256 + (int)((word >> 24) & 0xFF)]
                ^ tables[3 * 256 + (int)((word >> 32) & 0xFF)]
                ^ tables[2 * 256 + (int)((word >> 40) & 0xFF)]
                ^ tables[1 * 256 + (int)((word >> 48) & 0xFF)]
                ^ tables[(int)(word >> 56)];
        }

        for (; i < data.Length; i++)
            state = tables[(int)((state ^ data[i]) & 0xFF)] ^ (state >> 8);

        return state;
    }

    private static uint[] CreateTables()
    {
        var tables = new uint[8 * 256];
        for (uint b = 0; b < 256; b++)
        {
            uint value = b;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? (value >> 1) ^ Polynomial : value >> 1;

            tables[b] = value;
        }

        for (int k = 1; k < 8; k++)
        {
            for (int b = 0; b < 256; b++)
            {
                uint previous = tables[(k - 1) * 256 + b];
                tables[k * 256 + b] = (previous >> 8) ^ tables[(int)(previous & 0xFF)];
            }
        }

        return tables;
    }
}
