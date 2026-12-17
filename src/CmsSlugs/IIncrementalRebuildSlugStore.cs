namespace CmsSlugs;

/// <summary>
/// A durable store that a full rebuild writes to as it reads, in batches, instead of handing it
/// everything in one <see cref="ISlugStore.Rebuild"/> at the end. An interrupted rebuild therefore
/// keeps every batch it has written, and the next run tops it up. The rebuild writes each batch with
/// <see cref="ReplaceContent"/> and, only once it has read every item, calls
/// <see cref="RemoveContentNotIn"/> to drop content that no longer exists. While a rebuild runs,
/// readers see a mix of old and new entries, never an empty index.
/// </summary>
public interface IIncrementalRebuildSlugStore : ISlugStore
{
    /// <summary>
    /// Remove every slug of the contents in <paramref name="contentIds"/>, then set
    /// <paramref name="entries"/> (last write wins per slug and culture), as one batch. A content
    /// with no entries in the batch is left with no slugs.
    /// </summary>
    void ReplaceContent(ISet<string> contentIds, IReadOnlyCollection<SlugEntry> entries);

    /// <summary>
    /// Remove the slugs of every content whose id is not in <paramref name="contentIds"/>, plus any
    /// slug with no owner. Returns the number of slug entries removed.
    /// </summary>
    long RemoveContentNotIn(ISet<string> contentIds);
}
