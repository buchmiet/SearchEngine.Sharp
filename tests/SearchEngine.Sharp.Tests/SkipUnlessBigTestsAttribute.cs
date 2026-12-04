namespace SearchEngine.Sharp.Tests;

// Tests that build millions of documents run only when SEARCHENGINE_BIG_TESTS is set to 1 (they take seconds and
// hundreds of megabytes). SEARCHENGINE_BIG_N sets the number of documents (default 3,000,000).
public sealed class SkipUnlessBigTestsAttribute() : SkipAttribute(SkipReason)
{
    internal const string SkipReason = "Set SEARCHENGINE_BIG_TESTS=1 to run the multi-million document tests.";

    internal static int DocumentCount
        => int.TryParse(Environment.GetEnvironmentVariable("SEARCHENGINE_BIG_N"), out int n) && n > 0 ? n : 3_000_000;

    public override Task<bool> ShouldSkip(TestRegisteredContext context) =>
        Task.FromResult(Environment.GetEnvironmentVariable("SEARCHENGINE_BIG_TESTS") != "1");
}
