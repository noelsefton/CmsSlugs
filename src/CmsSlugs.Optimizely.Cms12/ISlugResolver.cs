namespace CmsSlugs.Optimizely.Cms12;

/// <summary>
/// The routing-side seam over <see cref="ISlugStore"/>: turns a (slug, culture) pair into a
/// <see cref="SlugResolution"/>. Depend on this rather than the concrete <see cref="SlugResolver"/>
/// so routers and URL-resolver hooks can be unit-tested against a stub, and so a host can decorate
/// resolution with caching or telemetry.
/// </summary>
public interface ISlugResolver
{
    /// <summary>False during the boot window / empty durable store — caller should fall through to its existing routing.</summary>
    bool IsReady { get; }

    /// <summary>Resolve (slug, culture) to a content reference plus data. Miss =&gt; false.</summary>
    bool TryResolve(string slug, string culture, out SlugResolution resolution);
}
