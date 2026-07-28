# CmsSlugs

Core of the [CmsSlugs](https://github.com/noelsefton/cmsslugs) family: a fast
`(slug, culture) -> content` index that keeps slug resolution off a search query on the hot path.

**You do not install this package directly.** It arrives transitively when you install a CMS
adapter, e.g. `CmsSlugs.Optimizely.Cms12`. It is `netstandard2.0` and knows nothing about any CMS.

## SlugEntry

The unit of the index. CMS-neutral, one entry per `(Slug, Culture)`; multiple slugs pointing at
the same content are multiple entries sharing a `ContentId`.

```csharp
public sealed record SlugEntry(
    string Slug,
    string Culture,
    string ContentId,                                   // neutral identity — a plain string, not a CMS type
    IReadOnlyDictionary<string, string>? Data = null);   // optional extra data, returned on resolve
```

`ContentId` is a plain string rather than a CMS type (e.g. `ContentReference`) or a generic `TId`,
so core never depends on a CMS package and storage providers never need an id codec — the CMS
adapter encodes its own identity into the string at the edge and parses it back.

`Data` values are strings only. It rides along with the entry and is returned on resolve, but is
**not indexed** — you look up by `(Slug, Culture)` and `Data` just comes back. Arbitrary object
values are rejected on purpose; format/parse richer types (dates, numbers) at the edge.

## ISlugStore

The store contract, implemented by `InMemorySlugStore` here and by each storage provider package.
Deliberately **synchronous** — `IPartialRouter` is synchronous, and a sync-over-async hop on the
hot path is worth avoiding.

```csharp
public interface ISlugStore
{
    bool IsReady { get; }            // false => caller should fall through to its existing routing
    long Count { get; }
    bool RequiresBootScan { get; }   // true for in-memory (rebuilt each start); false for durable stores

    bool TryResolve(string slug, string culture, out SlugEntry? entry);
    void Set(SlugEntry entry);
    void RemoveByContent(string contentId);
    void Rebuild(IEnumerable<SlugEntry> entries);
    SlugEntry? this[long index] { get; }
}
```

- **`TryResolve`** — the hot path. Returns the whole entry (`ContentId` + `Data`); a miss returns
  `false` and the caller falls through to its own routing.
- **`Set`** — add or overwrite one `(slug, culture)` mapping.
- **`RemoveByContent`** — removes every slug pointing at one content, via a reverse map, so a
  content's slugs are cleared without touching keys another content has since reclaimed. Call it
  before re-`Set` on change so a slug rename leaves no ghost entry, and unpublish (no entries
  produced) simply removes.
- **`Rebuild`** — full, atomic replacement. Marks the store ready.
- **`this[long index]`** — the entry at that ordinal, or `null` out of range. Display/diagnostics
  only, **not** the hot path — ordering is unspecified but stable within one call. Cost varies by
  store (see each provider's README).
- **Collisions** (two contents, same `(slug, culture)`): last write wins, reported via
  `ISlugWarningSink`.

## InMemorySlugStore

The default `ISlugStore`, used when no storage provider is installed.

- Forward map `key -> SlugEntry` (concurrent dictionary) plus a reverse map
  `contentId -> set<key>`, so `RemoveByContent` is collision-safe.
- `Rebuild` swaps the whole state atomically (build fresh, publish the reference) — readers never
  observe a half-built index.
- `RequiresBootScan = true`: the store is empty on every start, so a CMS adapter populates it at
  boot (see the adapter package's README for how to control that).

## Key normalization — `SlugKey`

One shared normalizer so every store's reads and writes agree on the key:

- `NormalizeSlug` — trim, strip leading/trailing `/`, lower-case (invariant).
- `NormalizeCulture` — trim, lower-case (invariant).
- `Compose(slug, culture)` — `"{normalizedCulture}|{normalizedSlug}"`. All stores route reads and
  writes through this; it is the only place the key format lives.

## ISlugWarningSink

Where the index reports collisions and bad entries. Core stays dependency-free (no
`Microsoft.Extensions.Logging`), so a store given no sink uses `NullSlugWarningSink` and drops
warnings; the CMS adapter registers an implementation that forwards to the CMS log.

## Choosing a store

With no storage provider installed you get `InMemorySlugStore`. Install
[`CmsSlugs.Redis`](https://www.nuget.org/packages/CmsSlugs.Redis) and call its
`AddCmsSlugsRedis(...)` extension to swap in a durable one — the provider replaces the `ISlugStore`
registration, so register exactly one.

A SQL Server provider (`CmsSlugs.MsSql`) exists in the repository but is not yet published.

Full setup and examples: <https://github.com/noelsefton/cmsslugs>.
