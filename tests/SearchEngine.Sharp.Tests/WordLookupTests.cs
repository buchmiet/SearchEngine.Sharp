using SearchEngine.Index;

namespace SearchEngine.Sharp.Tests;

// The span-keyed token table of a segment (WordLookup): every token is found by text with its own postings, and a text
// that is not a token is not found, whatever it shares with the tokens.
public class WordLookupTests
{
    // Tokens in the layout of IndexSegment (WordsArray, WordEnds, WordLengths); token i has i + 1 postings at offset
    // i * 1000, so a wrong index shows in the postings.
    private static (WordLookup Lookup, string[] Words) Build(IReadOnlyList<string> words)
    {
        var all = words.ToArray();
        var wordsArray = string.Concat(all).ToCharArray();
        var ends = new int[all.Length];
        var lengths = new int[all.Length];
        var offsets = new int[all.Length];
        var counts = new int[all.Length];
        int end = 0;
        for (int i = 0; i < all.Length; i++)
        {
            end += all[i].Length;
            ends[i] = end;
            lengths[i] = all[i].Length;
            offsets[i] = i * 1000;
            counts[i] = i + 1;
        }

        return (new WordLookup(wordsArray, ends, lengths, offsets, counts), all);
    }

    [Test]
    public async Task Every_token_is_found_with_its_own_postings()
    {
        var (lookup, words) = Build(["report", "final", "pdf", "a", "ab", "abc", "report2"]);

        for (int i = 0; i < words.Length; i++)
        {
            await Assert.That(lookup.TryGetValue(words[i], out var postings)).IsTrue();
            await Assert.That(postings.Offset).IsEqualTo(i * 1000);
            await Assert.That(postings.Count).IsEqualTo(i + 1);
            await Assert.That(lookup.IndexOf(words[i])).IsEqualTo(i);
            await Assert.That(lookup[words[i]].Count).IsEqualTo(i + 1);
        }
    }

    [Test]
    public async Task A_text_that_is_not_a_token_is_absent_even_when_it_shares_a_start_or_an_end_with_one()
    {
        var (lookup, _) = Build(["report", "final", "pdf"]);

        foreach (string absent in new[] { "", "r", "repor", "reports", "eport", "Report", "REPORT", "pd", "pdff", "finalpdf", "zzz" })
        {
            await Assert.That(lookup.TryGetValue(absent, out var postings)).IsFalse();
            await Assert.That(postings.Count).IsEqualTo(0);
            await Assert.That(lookup.ContainsKey(absent)).IsFalse();
        }

        await Assert.That(() => lookup["nothing"]).Throws<KeyNotFoundException>();
    }

    [Test]
    public async Task A_lookup_by_a_slice_of_a_longer_text_finds_the_token()
    {
        var (lookup, _) = Build(["report", "final"]);
        const string Text = "xx-final-report-yy";

        await Assert.That(lookup.IndexOf(Text.AsSpan(3, 5))).IsEqualTo(1);
        await Assert.That(lookup.IndexOf(Text.AsSpan(9, 6))).IsEqualTo(0);
        await Assert.That(lookup.IndexOf(Text.AsSpan(3, 6))).IsEqualTo(-1);
    }

    [Test]
    public async Task Unicode_tokens_are_compared_by_code_unit()
    {
        string[] words = ["żółć", "日本語", "😀😀", "😀", "naïve", "ß", "ẞ", "İ", "ı", "́e", "é"];
        var (lookup, all) = Build(words);

        for (int i = 0; i < all.Length; i++)
            await Assert.That(lookup.IndexOf(all[i])).IsEqualTo(i);

        // No folding or normalization: another spelling of the same letter is another token.
        await Assert.That(lookup.ContainsKey("zołć")).IsFalse();
        await Assert.That(lookup.ContainsKey("SS")).IsFalse();
        await Assert.That(lookup.ContainsKey("é")).IsFalse();
        await Assert.That(lookup.ContainsKey("😀😀😀")).IsFalse();
        await Assert.That(lookup.ContainsKey("\ud83d")).IsFalse(); // half of a surrogate pair
    }

    [Test]
    public async Task An_empty_table_finds_nothing()
    {
        var (lookup, _) = Build([]);

        await Assert.That(lookup.Count).IsEqualTo(0);
        await Assert.That(lookup.ContainsKey("a")).IsFalse();
        await Assert.That(lookup.ContainsKey("")).IsFalse();
    }

    // Many tokens fill the table past the point where linear probing runs into other tokens, and 1.2 million of them
    // contain, with near certainty, pairs that share all 32 bits of the hash (about 170 expected): those are told
    // apart by the text.
    [Test]
    public async Task Tokens_with_equal_slots_and_equal_hashes_are_told_apart_by_their_text()
    {
        const int Count = 1_200_000;
        var words = new string[Count];
        for (int i = 0; i < Count; i++)
            words[i] = "t" + i.ToString("x");

        var (lookup, all) = Build(words);

        var seen = new Dictionary<int, int>(Count);
        int sameHash = 0;
        for (int i = 0; i < Count; i++)
        {
            if (!seen.TryAdd(WordLookup.Hash(all[i]), i))
                sameHash++;
        }

        await Assert.That(sameHash).IsGreaterThan(0);

        int wrong = 0;
        for (int i = 0; i < Count; i++)
        {
            if (lookup.IndexOf(all[i]) != i)
                wrong++;
        }

        await Assert.That(wrong).IsEqualTo(0);

        int found = 0;
        for (int i = 0; i < Count; i += 7)
        {
            if (lookup.ContainsKey(all[i] + "!") || lookup.ContainsKey("u" + i.ToString("x")))
                found++;
        }

        await Assert.That(found).IsEqualTo(0);
    }
}
