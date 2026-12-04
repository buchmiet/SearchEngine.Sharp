using System.Buffers.Binary;
using SearchEngine.Snapshots;
using static SearchEngine.Sharp.Tests.SnapshotTestSupport;

namespace SearchEngine.Sharp.Tests;

// A damaged, cut or foreign file is rejected with InvalidDataException, whatever the damage. Damage that the checksums
// catch is made by flipping bytes and cutting the file; damage that a writer with a bug could produce, with every
// checksum correct, is made by rewriting the sections of a good file (SnapshotFile). Nothing is returned for such a
// file and nothing huge is allocated for it.
public class SnapshotCorruptionTests
{
    // Several segments, dead documents and facets, in a few hundred bytes.
    private static byte[] SmallFile()
    {
        var (_, provider, _) = ChangedIndex(SearchTokenization.Default, seed: 21, initial: 6, changes: 8);
        return Save(provider.Current);
    }

    private static byte[] MediumFile()
    {
        var (_, provider, _) = ChangedIndex(SearchTokenization.FileMask, seed: 22, initial: 400, changes: 70);
        return Save(provider.Current);
    }

    private static string? Outcome(byte[] bytes, bool forwardOnly = false)
    {
        try
        {
            using Stream stream = forwardOnly ? new ForwardOnlyStream(new MemoryStream(bytes)) : new MemoryStream(bytes);
            IndexSnapshot.ReadFrom(stream);
            return "loaded";
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    [Test]
    public async Task The_files_the_tests_damage_are_valid_and_have_the_shape_the_tests_need()
    {
        var small = SnapshotFile.Parse(SmallFile());
        await Assert.That(Outcome(SmallFile())).IsEqualTo("loaded");
        await Assert.That(Outcome(MediumFile())).IsEqualTo("loaded");
        await Assert.That(small.Sections.Count(s => s.Tag == "SEGM")).IsGreaterThan(1);
        await Assert.That(small.Sections.Any(s => s.Tag == "DEAD")).IsTrue();
        await Assert.That(small.Sections.Any(s => s.Tag == "FACT")).IsTrue();
        await Assert.That(small.Rebuild().AsSpan().SequenceEqual(SmallFile())).IsTrue();
    }

    [Test]
    public async Task A_file_cut_at_any_length_is_rejected()
    {
        byte[] file = SmallFile();
        for (int length = 0; length < file.Length; length++)
        {
            await Assert.That(Outcome(file[..length])).IsNull().Because($"cut at {length} of {file.Length}");
            await Assert.That(Outcome(file[..length], forwardOnly: true)).IsNull().Because($"cut at {length} of {file.Length}, forward only");
        }
    }

    [Test]
    public async Task A_file_cut_at_and_around_every_section_boundary_or_at_a_random_point_is_rejected()
    {
        byte[] file = MediumFile();
        var parsed = SnapshotFile.Parse(file);
        var cuts = new SortedSet<int>();
        foreach (int boundary in parsed.Boundaries)
        {
            foreach (int delta in new[] { -1, 0, 1, 11, 12, 13 })
            {
                if (boundary + delta >= 0 && boundary + delta < file.Length)
                    cuts.Add(boundary + delta);
            }
        }

        var random = new Random(5);
        for (int i = 0; i < 300; i++)
            cuts.Add(random.Next(file.Length));

        foreach (int cut in cuts)
            await Assert.That(Outcome(file[..cut])).IsNull().Because($"cut at {cut} of {file.Length}");
    }

    [Test]
    public async Task Changing_any_byte_of_a_file_is_detected()
    {
        byte[] file = SmallFile();
        foreach (byte mask in new byte[] { 0x01, 0x80, 0xFF })
        {
            for (int i = 0; i < file.Length; i++)
            {
                var damaged = (byte[])file.Clone();
                damaged[i] ^= mask;
                await Assert.That(Outcome(damaged)).IsNull().Because($"byte {i} xor {mask:X2}");
            }
        }
    }

    [Test]
    public async Task Flipping_random_bits_of_a_large_file_is_detected()
    {
        byte[] file = MediumFile();
        var random = new Random(6);
        for (int i = 0; i < 400; i++)
        {
            var damaged = (byte[])file.Clone();
            int flips = random.Next(1, 4);
            for (int f = 0; f < flips; f++)
                damaged[random.Next(damaged.Length)] ^= (byte)(1 << random.Next(8));

            if (damaged.AsSpan().SequenceEqual(file))
                continue;

            await Assert.That(Outcome(damaged)).IsNull().Because($"iteration {i}");
        }
    }

    [Test]
    public async Task Foreign_files_are_rejected_by_their_first_bytes()
    {
        byte[][] foreign =
        [
            [],
            [0x89],
            "{ \"not\": \"a snapshot\" }"u8.ToArray(),
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0],
            [0x50, 0x4B, 0x03, 0x04, 0x14, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0],
            new byte[4096],
            [.. new Random(1).GetItems<byte>(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray(), 4096)],
        ];

        foreach (byte[] bytes in foreign)
            await Assert.That(Outcome(bytes)).IsNull();

        // A snapshot with a text-mode transfer: the CR LF of the signature became LF.
        byte[] file = SmallFile();
        var converted = file.Take(5).Concat(file.Skip(6)).ToArray();
        await Assert.That(Outcome(converted)).IsNull();
    }

    [Test]
    public async Task A_file_of_another_format_version_is_rejected_with_a_message_that_says_to_rebuild()
    {
        byte[] file = SmallFile();
        foreach (uint version in new uint[] { 0, 2, 7, uint.MaxValue })
        {
            var other = (byte[])file.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(other.AsSpan(8), version);
            var exception = await Assert.That(() => Load(other)).ThrowsExactly<InvalidDataException>();
            await Assert.That(exception!.Message).Contains($"format version {version}");
            await Assert.That(exception.Message).Contains("Rebuild the index");
        }

        // Whatever follows the header of a future version, the version is checked first.
        var future = file[..12];
        BinaryPrimitives.WriteUInt32LittleEndian(future.AsSpan(8), 2);
        var cut = await Assert.That(() => Load(future)).ThrowsExactly<InvalidDataException>();
        await Assert.That(cut!.Message).Contains("format version 2");
    }

    [Test]
    public async Task Every_error_names_what_to_do()
    {
        byte[] file = SmallFile();
        var cut = await Assert.That(() => Load(file[..(file.Length / 2)])).ThrowsExactly<InvalidDataException>();
        await Assert.That(cut!.Message).Contains("rebuild the index");
        var flipped = (byte[])file.Clone();
        flipped[file.Length / 2] ^= 1;
        var damaged = await Assert.That(() => Load(flipped)).ThrowsExactly<InvalidDataException>();
        await Assert.That(damaged!.Message).Contains("rebuild the index");
    }

    // ── Damage with correct checksums ──

    private static IEnumerable<(string Name, Func<SnapshotFile, SnapshotFile> Damage)> Damages()
    {
        yield return ("an unknown header flag", f => f.Edit("META", 0, p => p[0] = 1));
        yield return ("unknown unicode options", f => f.Edit("META", 0, p => p[4] = 16));
        yield return ("one more segment than there are", f => f.Edit("META", 0, p => p[8]++));
        yield return ("one fewer segment than there are", f => f.Edit("META", 0, p => p[8]--));
        yield return ("a wrong document count", f => f.Edit("META", 0, p => p[12]++));
        yield return ("zero segments with documents", f => f.Edit("META", 0, p => p[8] = 0));
        yield return ("a separator text longer than the header", f => f.Edit("META", 0, p => p[16] = 0xFF));
        yield return ("a header with trailing bytes", f => f.Edit("META", 0, p => { }, append: [1, 2, 3]));
        yield return ("an absurd segment count", f => f.Edit("META", 0, p => BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(8), uint.MaxValue)));

        yield return ("no end section", f => f.Without("END!"));
        yield return ("a wrong segment count in the trailer", f => f.Edit("END!", 0, p => p[0]++));
        yield return ("a wrong file checksum in the trailer", f => f.Edit("END!", 0, p => p[4] ^= 1));
        yield return ("a section missing from the middle", f => f.Without("PCNT", 1));
        yield return ("a section twice", f => f.Duplicate("POFF", 0));
        yield return ("two sections swapped", f => f.Swap("RIDS", 0, "WRUN", 0));
        yield return ("a section of another segment in place of this one", f => f.Replace("RIDS", 1, f.Payload("RIDS", 0)));
        yield return ("a tag that is not the next one", f => f.Retag("TCHR", 0, "XXXX"));

        yield return ("a segment with no documents", f => f.Segment(0, c => c[0] = 0));
        yield return ("a segment with too many documents", f => f.Segment(0, c => c[0] = uint.MaxValue));
        yield return ("more documents than the stream holds", f => f.Segment(0, c => c[0] = 1 << 29));
        yield return ("more tokens than characters", f => f.Segment(0, c => c[1] = c[2] + 1));
        yield return ("tokens without characters", f => f.Segment(0, c => c[2] = 0));
        yield return ("a longer token array than its header", f => f.Segment(0, c => c[2]++));
        yield return ("a facet count that the sections do not have", f => f.Segment(0, c => c[7]++));
        yield return ("an absurd facet count", f => f.Segment(0, c => c[7] = uint.MaxValue));
        yield return ("dead documents without a dead section", f => f.Segment(0, c => c[8] = c[8] == 0 ? 1u : 0));
        yield return ("a dead count that is all documents", f => f.Segment(0, c => c[8] = c[0]));
        yield return ("an absurd run count", f => f.Segment(0, c => c[3] = uint.MaxValue));
        yield return ("an absurd posting byte count", f => f.Segment(0, c => c[4] = uint.MaxValue));
        yield return ("a posting byte count shorter than the padding", f => f.Segment(0, c => c[4] = 3));

        yield return ("a duplicate id in a segment", f => f.Ints("RIDS", 0, a => a[1] = a[0]));
        yield return ("a token run of length 0", f => f.Uints("WRUN", 0, a => a[^2] = 0));
        yield return ("token runs that ascend", f => f.Uints("WRUN", 0, a => (a[0], a[2]) = (a[2], a[0])));
        yield return ("a token run of count 0", f => f.Uints("WRUN", 0, a => a[1] = 0));
        yield return ("token runs that do not add up", f => f.Uints("WRUN", 0, a => a[1]++));
        yield return ("a posting count of 0", f => f.Ints("PCNT", 0, a => a[0] = 0));
        yield return ("a negative posting count", f => f.Ints("PCNT", 0, a => a[0] = -2));
        yield return ("a posting count above the document count", f => f.Ints("PCNT", 0, a => a[0] = int.MaxValue));
        yield return ("a singleton that claims two documents", f => f.Singleton(0, (counts, offsets, i) => counts[i] = 2));
        yield return ("a packed list that claims one document", f => f.Packed(0, (counts, offsets, i) => counts[i] = 1));
        yield return ("a singleton ordinal beyond the segment", f => f.Singleton(0, (counts, offsets, i) => offsets[i] = int.MaxValue));
        yield return ("a negative singleton ordinal", f => f.Singleton(0, (counts, offsets, i) => offsets[i] = -1));
        yield return ("a packed list that starts elsewhere", f => f.Packed(0, (counts, offsets, i) => offsets[i] += 1));
        yield return ("a packed list at a negative start", f => f.Packed(0, (counts, offsets, i) => offsets[i] = ~(offsets[i] + 1_000_000)));
        yield return ("a block of width 31", f => f.PackedBytes(0, (bytes, start) => bytes[start] = 31));
        yield return ("a block of width 64", f => f.PackedBytes(0, (bytes, start) => bytes[start] = 64));
        yield return ("a first gap that leaves the segment", f => f.PackedBytes(0, (bytes, start) => { bytes[start] = 29; bytes[start + 1] = 0xFF; bytes[start + 2] = 0xFF; }));
        yield return ("posting bytes cut short", f => f.Bytes("PBYT", 0, b => b[..^9]));
        yield return ("posting bytes with extra bytes", f => f.Bytes("PBYT", 0, b => [.. b, 0, 0, 0, 0]));
        yield return ("a bitmap with a wrong word count", f => f.Bitmap(0, (words, at) => words[at] += 1UL << 32));
        yield return ("a bitmap that starts beyond the segment", f => f.Bitmap(0, (words, at) => words[at] = (words[at] & ~0xFFFFFFFFUL) | 0x7FFFFFFF));
        yield return ("a bitmap with a missing bit", f => f.Bitmap(0, (words, at) => words[at + 1] &= words[at + 1] - 1));
        yield return ("a bitmap with an extra bit", f => f.Bitmap(0, (words, at) => words[at + 1] = ~0UL));
        yield return ("a bitmap word beyond the segment", f => f.Bitmap(0, (words, at) => words[at + (int)(words[at] >> 32)] |= 1UL << 63));
        yield return ("a bitmap array with extra words", f => f.Ulongs("PBMP", 0, w => [.. w, 0UL]));
        yield return ("sort texts that do not start at 0", f => f.Ints("TSTR", 0, a => a[0] = 1));
        yield return ("sort texts that descend", f => f.Ints("TSTR", 0, a => (a[1], a[2]) = (a[3], a[1])));
        yield return ("sort texts that end early", f => f.Ints("TSTR", 0, a => a[^1]--));
        yield return ("sort texts that end late", f => f.Ints("TSTR", 0, a => a[^1] = int.MaxValue));
        yield return ("two tokens that are the same", f => f.DuplicateToken(0));
        yield return ("a facet twice", f => f.Retarget("FACT", 1, f.Payload("FACT", 0)));
        yield return ("a facet name that is longer than its section", f => f.Edit("FACT", 0, p => p[0] += 2));
        yield return ("a dead set with a missing bit", f => f.Ulongs("DEAD", 0, w => { w[0] &= w[0] - 1; return w; }));
        yield return ("a dead set with an extra bit", f => f.Ulongs("DEAD", 0, w => { w[0] = ~0UL; return w; }));
        yield return ("a dead set with a bit beyond the segment", f => f.Ulongs("DEAD", 0, w => { w[^1] |= 1UL << 63; return w; }));
        yield return ("a dead set with the wrong number of words", f => f.Ulongs("DEAD", 0, w => [.. w, 0UL]));
        yield return ("an id that is live in two segments", f => f.LiveIdTwice());
    }

    public static IEnumerable<string> DamageNames() => Damages().Select(d => d.Name);

    [Test]
    [MethodDataSource(nameof(DamageNames))]
    public async Task Damage_that_keeps_every_checksum_correct_is_rejected_by_the_checks_of_the_content(string name)
    {
        var good = SnapshotFile.Parse(WellFormedFile());
        var (_, damage) = Damages().First(d => d.Name == name);
        byte[] damaged = damage(good).Rebuild();

        await Assert.That(damaged.AsSpan().SequenceEqual(WellFormedFile())).IsFalse();
        await Assert.That(Outcome(damaged)).IsNull().Because(name);
        await Assert.That(Outcome(damaged, forwardOnly: true)).IsNull().Because(name + ", forward only");
    }

    // Segment 0 and segment 1 have tokens with one, two or many documents, so every form of a list is there. Facets,
    // a dead set in segment 0 and an unchanged copy of a segment are in the file for the damage to find.
    private static byte[]? _wellFormed;

    private static byte[] WellFormedFile() => _wellFormed ??= SnapshotFile.BuildWellFormed();

    [Test]
    public async Task The_well_formed_file_is_valid_and_has_the_forms_the_damage_needs()
    {
        byte[] file = WellFormedFile();
        var snapshot = Load(file);
        var segment = snapshot.Segments[0];
        await Assert.That(Outcome(file)).IsEqualTo("loaded");
        await Assert.That(snapshot.Segments.Length).IsEqualTo(2);
        await Assert.That(snapshot.Dead[0]).IsNotNull();
        await Assert.That(segment.PostingOffsets.Zip(segment.PostingCounts).Any(p => p.First < 0)).IsTrue();
        await Assert.That(segment.PostingOffsets.Zip(segment.PostingCounts).Any(p => p.First >= 0 && p.Second > 1)).IsTrue();
        await Assert.That(segment.PostingCounts.Contains(1)).IsTrue();
        await Assert.That(segment.FacetColumns.Count).IsGreaterThan(1);
        await Assert.That(segment.WordLengths.Zip(segment.WordLengths.Skip(1)).Any(p => p.First == p.Second)).IsTrue();
    }

    // ── Random damage with correct checksums ──

    // Whatever a few changed bytes in the payload of a section do, the file is rejected or it loads into a snapshot that
    // every query can run on: nothing is allowed to fail later with another exception.
    [Test]
    public async Task Random_damage_with_correct_checksums_never_gives_a_snapshot_that_fails_later()
    {
        byte[] file = WellFormedFile();
        var good = SnapshotFile.Parse(file);
        var random = new Random(2026);
        int loadedCount = 0;
        for (int i = 0; i < 1500; i++)
        {
            var damaged = good.Mutate(random);
            byte[] bytes = damaged.Rebuild();
            IndexSnapshot snapshot;
            try
            {
                snapshot = Load(bytes);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            catch (PlatformNotSupportedException) when (!TextFolder.IsNormalizationAvailable)
            {
                // The damage set Compose or RemoveDiacritics, which globalization-invariant mode cannot run: the
                // documented rejection of such a snapshot on this platform.
                continue;
            }

            loadedCount++;
            var answers = Answers(snapshot);
            await Assert.That(answers.Any(a => a.EndsWith("Exception", StringComparison.Ordinal))).IsFalse().Because($"iteration {i}");
            // The loaded snapshot can be written and loaded again.
            await Assert.That(Answers(RoundTrip(snapshot))).IsEquivalentTo(answers, CollectionOrdering.Matching);
        }

        // Most changes fall into data that the checks cannot tell from other data (ids, sort texts, facet values).
        await Assert.That(loadedCount).IsGreaterThan(0);
    }

    // ── Lengths that are absurd ──

    [Test]
    public async Task Declared_sizes_that_no_stream_holds_allocate_nothing_before_the_read_fails()
    {
        var good = SnapshotFile.Parse(WellFormedFile());
        foreach (var damaged in new[]
        {
            good.Segment(0, c => c[0] = 1 << 29).Rebuild(),
            good.Segment(0, c => { c[0] = 1 << 29; c[2] = int.MaxValue / 2; c[1] = 1 << 20; c[3] = 1; }).Rebuild(),
            good.Segment(0, c => { c[5] = int.MaxValue / 4; c[4] = int.MaxValue / 2; }).Rebuild(),
            good.Segment(0, c => { c[7] = 1 << 20; }).Rebuild(),
        })
        {
            foreach (bool forwardOnly in new[] { false, true })
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                string? outcome = Outcome(damaged, forwardOnly);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

                await Assert.That(outcome).IsNull();
                // The rented buffer is 256 KiB and a failing read has allocated at most a few of the small arrays.
                await Assert.That(allocated).IsLessThan(8L << 20);
            }
        }
    }

    [Test]
    public async Task A_section_that_declares_gigabytes_but_holds_a_few_bytes_allocates_at_most_the_first_growth_step()
    {
        var good = SnapshotFile.Parse(WellFormedFile());
        // The segment header promises 2^29 documents (a 2 GiB id array) and the file continues with a frame of that
        // length and 100 bytes. A stream that cannot say how much is left starts the array at 1 MiB and finds the end.
        byte[] head = good.Segment(0, c => c[0] = 1 << 29).RebuildUntil("RIDS", 0);
        var truncated = new List<byte>(head);
        truncated.AddRange(BitConverter.GetBytes(SnapshotFormat.Tag("RIDS")));
        truncated.AddRange(BitConverter.GetBytes((long)(1 << 29) * 4));
        truncated.AddRange(new byte[100]);

        long before = GC.GetAllocatedBytesForCurrentThread();
        string? outcome = Outcome([.. truncated], forwardOnly: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(outcome).IsNull();
        await Assert.That(allocated).IsLessThan(4L << 20);
    }

    // ── The file reader of the tests ──

    private sealed class Section(string tag, byte[] payload)
    {
        public string Tag { get; } = tag;
        public byte[] Payload { get; set; } = payload;
    }

    // A snapshot file as a list of sections, which can be changed and written again with correct checksums.
    private sealed class SnapshotFile
    {
        private readonly byte[] _header;
        internal List<Section> Sections { get; }

        private SnapshotFile(byte[] header, List<Section> sections)
        {
            _header = header;
            Sections = sections;
        }

        internal static SnapshotFile Parse(byte[] file)
        {
            var sections = new List<Section>();
            int position = 12;
            while (position < file.Length)
            {
                string tag = SnapshotFormat.TagName(BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(position)));
                int length = (int)BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(position + 4));
                sections.Add(new Section(tag, file.AsSpan(position + 12, length).ToArray()));
                position += 12 + length + 4;
            }

            return new SnapshotFile(file[..12], sections);
        }

        // The offsets at which a section starts, and the end.
        internal IEnumerable<int> Boundaries
        {
            get
            {
                int position = 12;
                yield return position;
                foreach (var section in Sections)
                {
                    position += 12 + section.Payload.Length + 4;
                    yield return position;
                }
            }
        }

        private SnapshotFile Copy() => new(_header, [.. Sections.Select(s => new Section(s.Tag, (byte[])s.Payload.Clone()))]);

        internal byte[] Rebuild() => RebuildUntil(null, 0, includeEnd: true);

        // The file up to, not including, the n-th section with the tag (checksums as Rebuild computes them).
        internal byte[] RebuildUntil(string? tag, int occurrence, bool includeEnd = false)
        {
            var output = new List<byte>(_header);
            uint fileChecksum = 0;
            int seen = 0;
            foreach (var section in Sections)
            {
                if (tag is not null && section.Tag == tag && seen++ == occurrence)
                    break;

                byte[] payload = section.Payload;
                if (section.Tag == "END!" && payload.Length == 8)
                {
                    // The trailer says the checksum of the sections before it; a test that damaged the trailer on
                    // purpose does it after this rebuild by changing its payload (Edit with the same effect).
                    payload = (byte[])payload.Clone();
                    BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), fileChecksum);
                    if (_keepTrailer is { } kept)
                        payload = kept;
                }

                var frame = new byte[12];
                BinaryPrimitives.WriteUInt32LittleEndian(frame, SnapshotFormat.Tag(section.Tag));
                BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(4), (ulong)payload.Length);
                uint crc = Crc32C.Append(Crc32C.Append(0, frame), payload);
                output.AddRange(frame);
                output.AddRange(payload);
                var crcBytes = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(crcBytes, crc);
                output.AddRange(crcBytes);
                fileChecksum = Crc32C.Append(fileChecksum, crcBytes);
            }

            return [.. output];
        }

        private byte[]? _keepTrailer;

        // A few bytes of the payload of one section change to other values.
        internal SnapshotFile Mutate(Random random)
        {
            var copy = Copy();
            var section = copy.Sections[random.Next(copy.Sections.Count)];
            if (section.Payload.Length == 0)
                return copy;

            for (int n = random.Next(1, 4); n > 0; n--)
            {
                int at = random.Next(section.Payload.Length);
                section.Payload[at] = random.Next(3) switch
                {
                    0 => (byte)random.Next(256),
                    1 => (byte)(section.Payload[at] + 1),
                    _ => (byte)(section.Payload[at] ^ (1 << random.Next(8))),
                };
            }

            return copy;
        }

        internal byte[] Payload(string tag, int occurrence) => Find(tag, occurrence).Payload;

        private Section Find(string tag, int occurrence)
            => Sections.Where(s => s.Tag == tag).ElementAt(occurrence);

        internal SnapshotFile Edit(string tag, int occurrence, Action<byte[]> change, byte[]? append = null)
        {
            var copy = Copy();
            var section = copy.Find(tag, occurrence);
            change(section.Payload);
            if (append is not null)
                section.Payload = [.. section.Payload, .. append];

            // An edit of the trailer is meant to reach the reader unchanged.
            if (tag == "END!")
                copy._keepTrailer = section.Payload;
            return copy;
        }

        internal SnapshotFile Replace(string tag, int occurrence, byte[] payload)
        {
            var copy = Copy();
            copy.Find(tag, occurrence).Payload = payload;
            return copy;
        }

        internal SnapshotFile Retarget(string tag, int occurrence, byte[] payload) => Replace(tag, occurrence, payload);

        internal SnapshotFile Retag(string tag, int occurrence, string newTag)
        {
            var copy = Copy();
            int index = copy.Sections.IndexOf(copy.Find(tag, occurrence));
            copy.Sections[index] = new Section(newTag, copy.Sections[index].Payload);
            return copy;
        }

        internal SnapshotFile Without(string tag, int occurrence = 0)
        {
            var copy = Copy();
            copy.Sections.Remove(copy.Find(tag, occurrence));
            return copy;
        }

        internal SnapshotFile Duplicate(string tag, int occurrence)
        {
            var copy = Copy();
            var section = copy.Find(tag, occurrence);
            copy.Sections.Insert(copy.Sections.IndexOf(section), new Section(tag, (byte[])section.Payload.Clone()));
            return copy;
        }

        internal SnapshotFile Swap(string tagA, int a, string tagB, int b)
        {
            var copy = Copy();
            var first = copy.Find(tagA, a);
            var second = copy.Find(tagB, b);
            int i = copy.Sections.IndexOf(first);
            int j = copy.Sections.IndexOf(second);
            (copy.Sections[i], copy.Sections[j]) = (second, first);
            return copy;
        }

        // The nine counts of the SEGM section of a segment.
        internal SnapshotFile Segment(int segment, Action<uint[]> change)
            => Edit("SEGM", segment, payload =>
            {
                var counts = new uint[9];
                for (int i = 0; i < 9; i++)
                    counts[i] = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4 * i));
                change(counts);
                for (int i = 0; i < 9; i++)
                    BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4 * i), counts[i]);
            });

        internal SnapshotFile Ints(string tag, int segment, Action<int[]> change)
            => Edit(tag, segment, payload =>
            {
                var copy = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(payload).ToArray();
                change(copy);
                copy.CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(payload));
            });

        internal SnapshotFile Uints(string tag, int segment, Action<uint[]> change)
            => Edit(tag, segment, payload =>
            {
                var copy = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(payload).ToArray();
                change(copy);
                copy.CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(payload));
            });

        internal SnapshotFile Bytes(string tag, int segment, Func<byte[], byte[]> change)
            => Replace(tag, segment, change((byte[])Find(tag, segment).Payload.Clone()));

        internal SnapshotFile Ulongs(string tag, int segment, Func<ulong[], ulong[]> change)
        {
            var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(Find(tag, segment).Payload).ToArray();
            return Replace(tag, segment, System.Runtime.InteropServices.MemoryMarshal.AsBytes(change(words).AsSpan()).ToArray());
        }

        internal SnapshotFile Ulongs(string tag, int segment, Action<ulong[]> change)
            => Ulongs(tag, segment, w => { change(w); return w; });

        // Edits the offsets of the first token of segment 0 that has the form the damage needs.
        internal SnapshotFile Singleton(int segment, Action<int[], int[], int> change) => EditPostings(segment, (c, o) => Array.FindIndex(c, x => x == 1), change);

        internal SnapshotFile Packed(int segment, Action<int[], int[], int> change) => EditPostings(segment, (c, o) => IndexWhere(c, o, (count, offset) => count > 1 && offset >= 0), change);

        private SnapshotFile EditPostings(int segment, Func<int[], int[], int> find, Action<int[], int[], int> change)
        {
            var counts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(Find("PCNT", segment).Payload).ToArray();
            var offsets = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(Find("POFF", segment).Payload).ToArray();
            int token = find(counts, offsets);
            if (token < 0)
                throw new InvalidOperationException("The test file has no such token.");

            change(counts, offsets, token);
            return Replace("PCNT", segment, System.Runtime.InteropServices.MemoryMarshal.AsBytes(counts.AsSpan()).ToArray())
                .Replace("POFF", segment, System.Runtime.InteropServices.MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray());
        }

        private static int IndexWhere(int[] counts, int[] offsets, Func<int, int, bool> predicate)
        {
            for (int i = 0; i < counts.Length; i++)
            {
                if (predicate(counts[i], offsets[i]))
                    return i;
            }

            return -1;
        }

        // Changes the posting bytes at the start of the first packed list.
        internal SnapshotFile PackedBytes(int segment, Action<byte[], int> change)
        {
            var counts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(Find("PCNT", segment).Payload).ToArray();
            var offsets = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(Find("POFF", segment).Payload).ToArray();
            int token = IndexWhere(counts, offsets, (count, offset) => count > 1 && offset >= 0);
            return Bytes("PBYT", segment, bytes =>
            {
                change(bytes, offsets[token]);
                return bytes;
            });
        }

        // Changes the words of the first bitmap: at is the index of its header word.
        internal SnapshotFile Bitmap(int segment, Action<ulong[], int> change)
        {
            var offsets = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(Find("POFF", segment).Payload).ToArray();
            int start = offsets.First(o => o < 0);
            return Ulongs("PBMP", segment, words => change(words, ~start));
        }

        // Two tokens of equal length become the same token.
        internal SnapshotFile DuplicateToken(int segment)
        {
            var runs = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(Find("WRUN", segment).Payload).ToArray();
            int start = 0;
            for (int r = 0; r < runs.Length; r += 2)
            {
                int length = (int)runs[r];
                if (runs[r + 1] >= 2)
                {
                    return Bytes("WCHR", segment, chars =>
                    {
                        chars.AsSpan(2 * start, 2 * length).CopyTo(chars.AsSpan(2 * (start + length)));
                        return chars;
                    });
                }

                start += length * (int)runs[r + 1];
            }

            throw new InvalidOperationException("The test file has no two tokens of one length.");
        }

        // Puts a live id of segment 0 into segment 1.
        internal SnapshotFile LiveIdTwice()
        {
            var snapshot = Load(Rebuild());
            int id = 0;
            for (int local = 0; local < snapshot.Segments[0].DocumentCount; local++)
            {
                if (snapshot.Dead[0]?.Contains(local) != true)
                {
                    id = snapshot.Segments[0].RecordIds[local];
                    break;
                }
            }

            int live = Enumerable.Range(0, snapshot.Segments[1].DocumentCount).First(l => snapshot.Dead[1]?.Contains(l) != true);
            return Ints("RIDS", 1, ids => ids[live] = id);
        }

        // Two segments, the first with dead documents, every form of posting list, facets and runs of equal tokens.
        internal static byte[] BuildWellFormed()
        {
            var random = new Random(77);
            var first = IndexSnapshotBuilder.BuildFoldedSegment(
                RandomEntries(random, 500).Select(p => new KeyValuePair<int, IndexedEntry>(p.Key, SearchTokenization.Default.FoldEntry(p.Value))),
                SearchTokenization.Default);
            var second = IndexSnapshotBuilder.BuildFoldedSegment(
                RandomEntries(random, 40, firstId: 10_000).Select(p => new KeyValuePair<int, IndexedEntry>(p.Key, SearchTokenization.Default.FoldEntry(p.Value))),
                SearchTokenization.Default);
            var dead = DeadSet.With(null, first.DocumentCount, [0, 3, 4, 100, 499]);
            var snapshot = new IndexSnapshot([first, second], [dead, null], SearchTokenization.Default);
            return Save(snapshot);
        }
    }
}
