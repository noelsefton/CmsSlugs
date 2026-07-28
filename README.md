# CmsSlugs

A NuGet package family that resolves `(slug, culture) -> content` from a fast in-memory map,
for use on the hot path of a CMS `IPartialRouter`. Built for Optimizely CMS 12 + Commerce,
designed CMS-neutral at the core so other CMSs and storage backends can plug in — but
deliberately concrete and readable, not a generic index engine.

## How it works

- **Core** (`CmsSlugs`) defines the index unit (`SlugEntry`: slug + culture + a neutral string
  `ContentId` + optional string-only `Data`) and the store contract (`ISlugStore`), and ships one
  shared key normalizer (trim, strip leading/trailing `/`, lower-case invariant, composed as
  `"{culture}|{slug}"`) so every store's reads and writes agree. `ContentId` is a plain string, not
  a CMS type or a generic `TId` — a CMS adapter encodes its own identity into it at the edge (e.g.
  the Optimizely adapter uses `"{contentLinkId}|{providerName}"`), so core never depends on a CMS
  package.
- The default `InMemorySlugStore` keeps a forward map (`key -> SlugEntry`) plus a reverse map
  (`contentId -> keys`), so `RemoveByContent` clears exactly one content's slugs without touching
  another content that has since reclaimed a key (collision-safe). `Rebuild` swaps the whole state
  atomically — build fresh, publish the reference — so readers never observe a half-built index. It
  reports `RequiresBootScan = true`: it is empty on every start, so a CMS adapter populates it at
  boot.
- **CMS adapters** (e.g. `CmsSlugs.Optimizely.Cms12`) bridge a CMS to core: you implement
  `ISlugSource` to supply slugs from your content, the adapter's content-event module keeps the
  index incremental as editors publish/move/delete, a scheduled job does full rebuilds, and a
  resolver wraps `ISlugStore` for your `IPartialRouter`.
- **Storage providers** (`CmsSlugs.MsSql`, `CmsSlugs.Redis`) are alternative durable `ISlugStore`
  implementations for scale beyond a single process — install at most one. With none installed,
  slugs live in the core's in-memory store and are rebuilt from scratch on every start.

Every adapter and provider references **core only**: a CMS adapter never references a storage
provider and vice versa, so the two axes — where slugs come from, where the index lives — combine
freely. See each package's own README (linked below) for its full API surface.

## Packages

| Package | Role | Target | Published |
| --- | --- | --- | --- |
| `CmsSlugs` | Core: `SlugEntry`, `ISlugStore`, key normalization, in-memory store | netstandard2.0 | ✅ |
| `CmsSlugs.Optimizely.Cms12` | Optimizely CMS 12 adapter: source contract, id codec, event module (+ boot scan), rebuild job, resolver | net6.0 | ✅ |
| `CmsSlugs.Redis` | Durable `ISlugStore` over Redis (hash per slug) | netstandard2.0 | ✅ |
| `CmsSlugs.MsSql` | Durable `ISlugStore` over SQL Server (Data as a JSON column) | netstandard2.0 | not yet |

Also in the solution, but never packed:

| Project | Role | Target |
| --- | --- | --- |
| `src/tests/CmsSlugs.Tests` | Core unit tests (xUnit + NSubstitute + Shouldly) | net8.0 |
| `src/tests/Optimizely.Cms12.Test` | Manual CMS 12 + Commerce harness site | net8.0 |

Install one CMS adapter and, optionally, one storage provider. `CmsSlugs` arrives transitively —
nobody installs it directly.

```bash
dotnet add package CmsSlugs.Optimizely.Cms12
dotnet add package CmsSlugs.Redis          # optional; without a store the index stays in-memory
```

Dependency rule: every adapter and provider references **core only**. A CMS adapter never
references a storage provider and vice versa. The core and the storage providers are
`netstandard2.0`, so an adapter for another CMS generation reuses them unchanged.

## Restore / build

`CmsSlugs.Optimizely.Cms12` pulls `EPiServer.*` packages, so restore needs the Optimizely feed —
it is configured in [`src/NuGet.config`](src/NuGet.config).

```bash
cd src
dotnet restore CmsSlugs.sln
dotnet build CmsSlugs.sln -c Release
dotnet test tests/CmsSlugs.Tests
```

## Packing

```bash
cd src
dotnet pack CmsSlugs.sln -c Release                             # -> ../artifacts/*.nupkg + *.snupkg
dotnet pack CmsSlugs.sln -c Release -p:VersionSuffix=preview.1  # prerelease
```

The version is set once, as `VersionPrefix` in
[`src/Directory.Build.props`](src/Directory.Build.props); all four packages version in lockstep.
Each package carries XML docs, its own README, the shared icon, SourceLink metadata and a
`.snupkg` symbol package.

## Wiring (Optimizely CMS 12)

Register services from an `IConfigurableModule`:

```csharp
[InitializableModule]
public sealed class CmsSlugsConfiguration : IConfigurableModule
{
    public void ConfigureContainer(ServiceConfigurationContext context)
    {
        var services = context.Services;

        services.AddCmsSlugs();                                     // resolver + default in-memory store
        services.AddSingleton<ISlugSource, MySlugSource>();          // your slug-building logic
        services.AddSingleton<IPartialRouter, SlugPartialRouter>();  // see below

        // Optional durable store (replaces the in-memory default — register one, not both):
        // services.AddCmsSlugsSqlServer(connectionString);          // CmsSlugs.MsSql
        // services.AddCmsSlugsRedis("localhost:6379");              // CmsSlugs.Redis
    }

    public void Initialize(InitializationEngine context) { }
    public void Uninitialize(InitializationEngine context) { }
}
```

Use `ISlugResolver` inside your `IPartialRouter` and return `null` on a miss, so behaviour degrades
to whatever routing you already have:

```csharp
public sealed class SlugPartialRouter : IPartialRouter<StartPage, CatalogContentBase>
{
    private readonly ISlugResolver _resolver;
    private readonly IContentLoader _contentLoader;

    public SlugPartialRouter(ISlugResolver resolver, IContentLoader contentLoader)
        => (_resolver, _contentLoader) = (resolver, contentLoader);

    public object? RoutePartial(StartPage content, UrlResolverContext context)
    {
        var segment = context.GetNextSegment();
        if (segment.Next.IsEmpty)
            return null;

        if (!_resolver.IsReady)
            return null;                                     // boot window -> next router / 404

        var slug = segment.Next.ToString();
        var culture = context.RequestedLanguage?.Name
                      ?? context.ContentLanguage?.Name
                      ?? CultureInfo.CurrentUICulture.Name;

        if (_resolver.TryResolve(slug, culture, out var hit)  // hit.Data is available too
            && _contentLoader.TryGet<CatalogContentBase>(hit.ContentLink, out var target))
        {
            context.RemainingSegments = segment.Remaining;
            return target;
        }

        return null;                                         // miss -> next router / 404
    }

    public PartialRouteData? GetPartialVirtualPath(CatalogContentBase content, UrlGeneratorContext context)
        => null;
}
```

In CMS 12 the DI registration of `IPartialRouter` is the complete registration —
`PartialRouteHandler` receives every registered router.

**Gotcha:** `IPartialRouter` only runs once content routing has matched a real content node and
left a remaining path — a bare `/{slug}` directly under the start page matches no child content,
so partial routing is never reached for it. See
[`CmsSlugs.Optimizely.Cms12`'s README](src/CmsSlugs.Optimizely.Cms12/README.md#routing-bare-root-level-slugs)
for the fix.

For a durable store, run the **"Rebuild Slug Index"** scheduled job once after deploy to seed it.
Create the SQL table from [`src/CmsSlugs.MsSql/schema.sql`](src/CmsSlugs.MsSql/schema.sql).

A working end-to-end example of all of the above lives in
[`src/tests/Optimizely.Cms12.Test/Slugs/`](src/tests/Optimizely.Cms12.Test/Slugs/).

## Licence

[MIT](LICENSE).
