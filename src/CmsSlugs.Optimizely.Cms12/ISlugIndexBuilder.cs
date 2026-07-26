using System;

namespace CmsSlugs.Optimizely.Cms12;

/// <summary>
/// Populates an <see cref="ISlugStore"/> from an <see cref="ISlugSource"/>. Injected into the boot
/// scan and the rebuild job so both can be tested without performing a real catalog scan, and so a
/// host can wrap the build with its own throttling or instrumentation.
/// </summary>
public interface ISlugIndexBuilder
{
    /// <summary>
    /// Build/replace the index. <paramref name="stopRequested"/> lets a scheduled job cancel
    /// cooperatively. Worker count comes from <see cref="SlugIndexOptions.MaxDegreeOfParallelism"/>
    /// (0 =&gt; processor count).
    /// </summary>
    void Rebuild(
        ISlugStore store,
        ISlugSource source,
        SlugIndexDiagnostics diagnostics,
        SlugIndexOptions? options = null,
        Func<bool>? stopRequested = null);
}
