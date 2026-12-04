using SearchEngine.Snapshots;

namespace SearchEngine;

/// <summary>
/// Optional behavior of an <see cref="IndexUpdater"/>.
/// </summary>
/// <remarks>
/// A new instance keeps the default of every option: nothing is built ahead of a query.
/// </remarks>
public sealed class IndexUpdaterOptions
{
    private int _warmUpMinimumDocuments = 100_000;

    /// <summary>
    /// Gets the structures that the updater builds on a background thread after it publishes a large segment, so the
    /// first query of each kind does not pay for the build. The default is <see cref="WarmUpStructures.None"/>.
    /// </summary>
    /// <remarks>
    /// <para>A segment is large when it has at least <see cref="WarmUpMinimumDocuments"/> documents. One is published
    /// by <see cref="IIndexUpdater.RebuildFrom(IDictionary{int, string})"/> and its overloads, by a change that adds that many
    /// documents at once, by a background merge, and by the registered index of
    /// <see cref="DependencyInjection.ServiceCollectionExtensions"/> when it starts from initial entries.</para>
    /// <para>Warming never delays a change or a query. A query that needs a structure while it is being built waits
    /// for that build instead of starting another. A segment that a later change has replaced is skipped. The order
    /// that natural sort needs for the documents outside the largest segment belongs to one snapshot and is not
    /// warmed here; <see cref="IndexSnapshot.WarmUp(WarmUpStructures)"/> builds it.</para>
    /// </remarks>
    public WarmUpStructures WarmUp { get; init; }

    /// <summary>
    /// Gets the smallest number of documents a segment has to hold to be warmed. The default is 100,000.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int WarmUpMinimumDocuments
    {
        get => _warmUpMinimumDocuments;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _warmUpMinimumDocuments = value;
        }
    }
}
