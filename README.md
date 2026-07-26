# CmsSlugs

A NuGet package family that resolves `(slug, culture) -> content` from a fast in-memory map
instead of an Optimizely Find query on the hot path. See
[`docs/cmsSlugs-Specification.md`](docs/cmsSlugs-Specification.md) for the full design.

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

For a durable store, run the **"Rebuild Slug Index"** scheduled job once after deploy to seed it.
Create the SQL table from [`src/CmsSlugs.MsSql/schema.sql`](src/CmsSlugs.MsSql/schema.sql).

A working end-to-end example of all of the above lives in
[`src/tests/Optimizely.Cms12.Test/Slugs/`](src/tests/Optimizely.Cms12.Test/Slugs/).

## Licence

[MIT](LICENSE).
