using SearchEngine.Snapshots;

namespace SearchEngine.Sharp.Tests;

// The checksum of the sections of a snapshot file (src/Snapshots/Serialization/Crc32C.cs): the published value, and the
// same value from the processor's instruction and from the table, at every length and alignment, in parts or whole.
public class Crc32CTests
{
    [Test]
    public async Task It_gives_the_published_check_values()
    {
        // CRC-32C of "123456789" (RFC 3720 and the CRC catalogue) and of 32 zero bytes (RFC 3720, appendix B.4).
        await Assert.That(Crc32C.Append(0, "123456789"u8)).IsEqualTo(0xE3069283u);
        await Assert.That(Crc32C.AppendSoftware(0, "123456789"u8)).IsEqualTo(0xE3069283u);
        await Assert.That(Crc32C.Append(0, new byte[32])).IsEqualTo(0x8A9136AAu);
        await Assert.That(Crc32C.Append(0, [])).IsEqualTo(0u);
    }

    [Test]
    public async Task The_instruction_and_the_table_agree_at_every_length_and_alignment()
    {
        var data = new byte[1000];
        new Random(3).NextBytes(data);
        for (int offset = 0; offset < 9; offset++)
        {
            for (int length = 0; length < 200; length++)
            {
                var slice = data.AsSpan(offset, length);
                await Assert.That(Crc32C.Append(0, slice)).IsEqualTo(Crc32C.AppendSoftware(0, slice));
            }
        }
    }

    [Test]
    public async Task Appending_in_parts_gives_the_checksum_of_the_whole()
    {
        var data = new byte[5000];
        new Random(4).NextBytes(data);
        uint whole = Crc32C.Append(0, data);
        var random = new Random(5);
        for (int i = 0; i < 50; i++)
        {
            int cut = random.Next(data.Length + 1);
            uint parts = Crc32C.Append(Crc32C.Append(0, data.AsSpan(0, cut)), data.AsSpan(cut));
            await Assert.That(parts).IsEqualTo(whole);
            await Assert.That(Crc32C.AppendSoftware(Crc32C.AppendSoftware(0, data.AsSpan(0, cut)), data.AsSpan(cut))).IsEqualTo(whole);
        }
    }
}
