# Saving and loading a snapshot

A snapshot file lets an application start with its index already built: write the current `IndexSnapshot` to a
stream before the application exits (or whenever it likes), and read it back on the next start instead of indexing
the source data again. The file is a point-in-time copy. It is not a transaction log: changes made after the snapshot
was published are not in it, and nothing makes a write that is interrupted safe by itself (see
[Writing a file safely](#writing-a-file-safely)).

What a restart costs, compared with a full build, is in
[Restart from a snapshot](performance.md#restart-from-a-snapshot).

## Using it

```csharp
using SearchEngine;
using SearchEngine.Snapshots;

// On exit, or on a timer: save what the running index has published (its IndexSnapshotProvider).
await using (var file = File.Create("index.snap"))
    await running.Current.WriteToAsync(file);

// On the next start: load it, serve queries from it and keep changing it.
IndexSnapshot snapshot;
await using (var file = File.OpenRead("index.snap"))
    snapshot = await IndexSnapshot.ReadFromAsync(file);

var provider = new IndexSnapshotProvider();
IndexUpdater updater = IndexUpdater.FromSnapshot(provider, snapshot);   // publishes the snapshot
var engine = new SearchEngineSharp(provider);
```

With dependency injection, pass the snapshot or a factory that loads it; the registered `IIndexUpdater` continues it:

```csharp
services.AddSearchEngineFromSnapshot(sp => IndexSnapshot.ReadFrom(File.OpenRead("index.snap")));
```

`ReadFrom` throws `InvalidDataException` for a file it does not accept. Catch it and build the index from its source
data, which is also what to do when the file does not exist:

```csharp
try { snapshot = IndexSnapshot.ReadFrom(file); }
catch (InvalidDataException) { snapshot = null; }   // rebuild, then save again
```

## What is in the file

The snapshot as it is: every segment with its token characters, posting lists, record ids, sort texts and facet
columns, the set of dead documents of each segment, and the tokenization (both separator sets and the
`UnicodeMatching` flags). A loaded snapshot has the same segments and the same dead documents, so every query returns
the same ids in the same order, `SnapshotOrder` included, and `IndexUpdater.FromSnapshot` continues from the same
state.

Not in the file: the names that were indexed (the index never kept them; queries return ids), and everything the
library derives from what is in the file. The derived structures are built again when a snapshot is loaded or on the
first query that needs them: the token lookup table and the id table are built by the load; the bigram index for
`Within`, the text order of the tokens for glob prefixes and the natural sort permutation are built by the first query
that needs them, as after a full build (see
[Work deferred to the first query](performance.md#work-deferred-to-the-first-query)).

### Keep the layout or compact first

`WriteTo` keeps the layout. It is the fast path, it needs no extra memory, and the loaded index is exactly the one that
was saved. After many changes that layout has several segments and dead documents, and the file carries both.
`IndexSnapshot.Compact()` returns a snapshot with the same live documents in one segment and no dead documents, by the
merge that the updater runs in the background (0.47 s for a million documents after 50,000 changes), and `snapshot.Compact().WriteTo(stream)`
writes that. Compact before saving when the index has seen a large share of its documents replaced or removed, or when
the file should be as small as it can be. Do not compact on every save of a large index: the updater already merges in
the background, and a loaded index keeps merging.

## Versions

The file starts with a format version. A version of the library reads exactly one format version, the one it writes.
The version changes whenever the layout below changes, and a file of another version is rejected with an
`InvalidDataException` whose message names both versions and says to rebuild the index from its source data and save
it again. There is no conversion between versions, so an application treats a snapshot file as a cache: a missing,
unreadable or outdated file means a full build, never an error for the user. The version is checked before anything
else is read, so a future file is reported as a version mismatch whatever follows its header.

The file also records the version of the library that wrote it, as text, for people who look into the file; the reader
does not use it.

## What a load checks

A load reads the stream once and throws `InvalidDataException`, and returns nothing, unless everything it reads
passes. It never allocates what a header declares before it has a reason to believe it:

- Every section has the expected tag, the exact length that the counts read before it imply, and a CRC-32C that
  matches. A trailer holds the number of segments and a checksum of the checksums of all sections, so a section that
  was dropped, repeated or exchanged for one from another file is found.
- On a stream that reports its length, a declared size larger than what is left of the stream is rejected before any
  array is allocated. On a stream that does not (a socket, a decompressor), an array larger than 1 MiB is allocated at
  1 MiB and doubled as data arrives, so a file that lies about a length costs memory in proportion to the bytes it
  holds.
- Counts are within the limits of an index (documents per segment, ordinals per snapshot, array lengths), and the
  header's document count matches the segments.
- Tokens are non-empty, sorted by descending length and distinct. Every posting list is walked as the query code reads
  it: lists follow one another with no gap and no overlap, a packed list has blocks of a valid width, holds exactly
  its count of ordinals and stays below the document count, a bitmap lies inside the segment, has exactly its count
  of bits set and none beyond the last document, and the posting arrays end where the last list ends.
- Sort text boundaries start at 0, never go down and end at the length of the character array. Facet names are unique.
- Record ids are unique in a segment, and a live id appears in one segment only. A dead set has exactly its declared
  number of bits, all inside the segment, and leaves a live document in it.
- The tokenization flags are known, and the `Compose` and `RemoveDiacritics` options throw
  `PlatformNotSupportedException` when the process runs in globalization-invariant mode, as the same preset does when
  it is created in code.

The checksums find accidental damage. They do not authenticate a file: someone who can write the file can write one
that passes every check and answers queries wrongly, because the texts the lists were built from are not in it. Load
only files your application wrote.

## Writing a file safely

`WriteTo` writes to the stream you give it and does not flush or dispose it. A write that fails leaves a partial file,
and the reader rejects a partial file. To replace an existing file without a window in which it is incomplete, write to
a temporary file in the same directory, flush it to disk, and move it over the old one:

```csharp
string temp = path + ".tmp";
await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
    await snapshot.WriteToAsync(file);
File.Move(temp, path, overwrite: true);
```

Writing a snapshot does not block queries or changes: the snapshot is immutable, and the updater keeps publishing new
ones meanwhile. The same snapshot always produces the same bytes.

## Platform

The file is little-endian. Writing and reading are supported on little-endian processors (x64, Arm64) and throw
`PlatformNotSupportedException` on a big-endian one. The file does not depend on the operating system, on the
process, or on the instruction set that computed its checksums.

## File format, version 1

All integers are little-endian. A character is a UTF-16 code unit (2 bytes). The reader and the writer are in
`src/Snapshots/Serialization`.

### Framing

| Part | Size | Content |
|---|---:|---|
| Signature | 8 | `89 53 45 53 4E 0D 0A 1A` (a byte above 0x7F, `SESN`, CR LF, SUB: a transfer that changes line endings or reads the file as text breaks it) |
| Format version | 4 | `u32`, 1 |
| Sections | | `META`, then for each segment `SEGM` and its arrays, then `END!` |

A section is:

| Part | Size | Content |
|---|---:|---|
| Tag | 4 | four ASCII characters |
| Payload length | 8 | `u64`, in bytes |
| Payload | length | |
| Checksum | 4 | CRC-32C (Castagnoli, polynomial 0x1EDC6F41, reflected, initial and final XOR 0xFFFFFFFF) of the tag, the length and the payload |

The sections of one file come in this fixed order, so a reader knows each tag and, from the counts it has read, each
length before it reads the payload.

### `META`

| Field | Type | Content |
|---|---|---|
| flags | `u32` | 0; a reader rejects any other value |
| unicode options | `u32` | the `UnicodeMatching` flags (only bits 1, 2, 4 and 8) |
| segment count | `u32` | |
| document count | `u32` | live documents in all segments |
| index separators | `u32` n, n characters | at most 65,536 characters |
| query separators | `u32` n, n characters | at most 65,536 characters |
| writer version | `u32` n, n characters | text, informational |

A preset whose separators equal those of `SearchTokenization.Default` or `SearchTokenization.FileMask` loads as that
shared instance.

### Per segment

`SEGM` holds nine `u32` counts: documents `D` (1 to 2^29), tokens `W`, token characters `C`, token length runs `R`,
posting bytes `P` (0, or at least 8), posting bitmap words `B`, sort text characters `S`, facets `F`, dead documents
`X` (less than `D`). The sections that follow:

| Tag | Content | Elements |
|---|---|---|
| `RIDS` | record ids, `int32` | `D` |
| `WRUN` | pairs (token length, number of tokens), `u32`; lengths strictly descending, the counts add up to `W` and the lengths times the counts to `C` | `2R` |
| `WCHR` | the characters of all tokens one after another, in order | `C` |
| `PCNT` | number of documents of each token, `int32` | `W` |
| `POFF` | where each list starts, `int32` | `W` |
| `PBYT` | packed posting blocks, then 8 zero bytes | `P` bytes |
| `PBMP` | bitmap posting lists, `u64` words | `B` |
| `TSTR` | start of each sort text in `TCHR`, `int32`, `D + 1` entries, from 0 to `S` | `D + 1` |
| `TCHR` | the characters of the sort texts one after another | `S` |
| `FACT` | one per facet, sorted ordinally by name: `u32` n, n characters of the name, then `int64` values | `4 + 2n + 8D` bytes |
| `DEAD` | only when `X` is not 0: one bit per document, `u64` words, bit i of word w is document 64w + i | `ceil(D / 64)` |

Token i is the next `length` characters of `WCHR`, where the lengths come from `WRUN` in order. The lists are
described where they are read, in `PostingList`: a token with one document has its ordinal in `POFF` and no payload; a
list with several starts at a byte offset of `PBYT` that is not negative, in blocks of 64 gaps; a list whose start is
negative is a bitmap at word `~start` of `PBMP`, a header word (first word index, number of words) followed by the
words. Lists of each kind follow one another in token order.

### `END!`

Two `u32`: the number of segments, and the CRC-32C of the concatenated checksums (4 bytes each) of all sections before
this one. A reader stops after this section and leaves the stream there, so several snapshots can follow one another in
one stream.

### What is not stored

Token end offsets (prefix sums of the lengths), the token lookup table and its hashes (string hashes are randomized
per process), the id table, the bigram index, the text order of the tokens, the natural sort permutation, and
`DocumentCount` and `UniqueWordCount`, which are computed.
