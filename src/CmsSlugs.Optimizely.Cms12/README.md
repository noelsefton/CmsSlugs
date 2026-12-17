# CmsSlugs.Optimizely.Cms12

Optimizely (EPiServer) **CMS 12** adapter for [CmsSlugs](https://github.com/noelsefton/cmsslugs).
Resolves `(slug, culture) -> content` from a fast index on the hot path.

```bash
dotnet add package CmsSlugs.Optimizely.Cms12
```

This is the package you install. `CmsSlugs` (core) comes with it. Optionally add
[`CmsSlugs.Redis`](https://www.nuget.org/packages/CmsSlugs.Redis) for a durable index; without it,
the index lives in memory and is rebuilt by a boot scan on every start. A SQL Server provider
(`CmsSlugs.MsSql`) exists in the repository but is not yet published.

## Requirements

- **.NET 6+** — this package targets `net6.0`. CMS 11 is not supported.
- **Optimizely CMS 12** (`EPiServer.CMS.Core` 12.x).
- **The Optimizely NuGet feed.** `EPiServer.CMS.Core` is not published to nuget.org, so restoring
  this package needs Optimizely's feed configured alongside it — as any Optimizely solution
  already will have:

  ```bash
  dotnet nuget add source https://api.nuget.optimizely.com/v3/index.json -n optimizely
  ```

## 1. Implement `ISlugSource`

The one thing you must write: the bridge from your content to `SlugEntry` values. Reuse whatever
slug-building logic the solution already has.

```csharp
public interface ISlugSource
{
    IEnumerable<ContentReference> GetContentLinks();          // cheap listing for a full rebuild
    IEnumerable<SlugEntry> Resolve(ContentReference contentLink);  // one item -> entries
    bool SupportsConcurrentResolve { get; }                   // true => Resolve may run on many threads
    void WarmUp();                                            // called once, single-threaded, before a parallel pass
    IEnumerable<SlugEntry> GetForContent(IContent content);   // incremental; empty => not routable
}
```

- **`GetContentLinks`** — cheap listing only (no per-item loading) of what a full rebuild indexes.
- **`Resolve`** — reads one item. Called concurrently when `SupportsConcurrentResolve` is `true`
  (after `WarmUp`); otherwise serially. Keep it free of threading code — `SlugIndexBuilder` owns
  the parallelism.
- **`SupportsConcurrentResolve`** — return `true` for the parallel speed-up on a full rebuild (the
  normal case: Optimizely content loading is thread-safe once lazily-built caches are warm).
  Return `false` only if `Resolve` can never be made concurrency-safe; the whole rebuild then scans
  serially regardless of `SlugIndexOptions.MaxDegreeOfParallelism`.
- **`WarmUp`** — called once, single-threaded, before the parallel pass. Prime any lazily-built
  shared caches `Resolve` touches (content-type model, provider metadata, etc.) — reading a cold
  cache from many threads at once is what corrupts a non-concurrent collection. No-op if there is
  nothing to warm.
- **`GetForContent`** — slugs for one changed content (incremental updates, called from content
  events). Returning nothing means "not routable" — the content stays out of, or is removed from,
  the index.

Example:

```csharp
public sealed class CatalogSlugSource : ISlugSource
{
    public IEnumerable<ContentReference> GetContentLinks() { /* cheap listing */ }
    public IEnumerable<SlugEntry> Resolve(ContentReference contentLink) { /* one item -> entries */ }
    public IEnumerable<SlugEntry> GetForContent(IContent content) { /* incremental updates */ }
    public bool SupportsConcurrentResolve => true;
    public void WarmUp() { }
}
```

## 2. Register

```csharp
[InitializableModule]
public sealed class CmsSlugsConfiguration : IConfigurableModule
{
    public void ConfigureContainer(ServiceConfigurationContext context)
    {
        var services = context.Services;

        services.AddCmsSlugs();                                     // resolver, builder, default store
        services.AddSingleton<ISlugSource, CatalogSlugSource>();
        services.AddSingleton<IPartialRouter, SlugPartialRouter>();

        // services.AddCmsSlugsRedis("localhost:6379");              // optional durable store
    }

    public void Initialize(InitializationEngine context) { }
    public void Uninitialize(InitializationEngine context) { }
}
```

Everything in `AddCmsSlugs()` uses `TryAdd`, so registering your own implementation first replaces
the default.

To configure `SlugIndexOptions` from `appsettings.json`, bind it yourself —
`services.Configure<SlugIndexOptions>(config.GetSection("CmsSlugs"))`. `ConfigureCmsSlugs(...)`
(or the `configure` argument to `AddCmsSlugs`) runs as a post-configure, so a code override wins
over the bound values regardless of call order.

### Index options

`SlugIndexOptions`:

- **`MaxDegreeOfParallelism`** (default `0` = one worker per logical processor) — worker threads
  fanning the per-item reads of a full build run by the **"Rebuild Slug Index"** job. Catalog reads
  are usually I/O-bound, so a value above the core count often helps; keep it under your SQL
  connection-pool limit if reads hit a database.
- **`BootScanOnStartup`** (default `true`) — whether the in-memory store's boot scan runs
  automatically at startup. Set `false` to skip it (e.g. a large catalog on a dev laptop, where
  scanning it on every start makes the site slow to come up); the index then stays empty until you
  run **"Rebuild Slug Index"** or content events populate individual entries.
- **`BootScanMaxDegreeOfParallelism`** (default `0` = a quarter of the logical processors, at
  least one) — worker threads for the startup boot scan. Lower than the job's on purpose: the boot
  scan runs while the site is starting and serving its first requests.
- **`BootScanDelay`** (default zero) — how long to wait after initialization completes before the
  boot scan starts, so the site can warm up first. The index stays not-ready until the scan ends.

Builds never use the shared thread pool: the boot scan runs on its own thread, and every build's
workers are dedicated below-normal-priority threads, so a long build cannot starve request handling
of threads.

A store that implements `IIncrementalRebuildSlugStore` (the Redis store does) is written to in
batches every 10 seconds as items are read, so a rebuild that is stopped or interrupted keeps
everything up to its last batch, and the next run tops it up. Content that no longer exists is removed only when a run reads every item. Other
stores receive one atomic `Rebuild` at the end.

## 3. Route

```csharp
public object? RoutePartial(StartPage content, UrlResolverContext context)
{
    var segment = context.GetNextSegment();
    if (segment.Next.IsEmpty) return null;

    if (!_resolver.IsReady) return null;                 // boot window -> next router / 404

    var culture = context.RequestedLanguage?.Name
                  ?? context.ContentLanguage?.Name
                  ?? CultureInfo.CurrentUICulture.Name;

    if (_resolver.TryResolve(segment.Next.ToString(), culture, out var hit)
        && _contentLoader.TryGet<CatalogContentBase>(hit.ContentLink, out var target))
    {
        context.RemainingSegments = segment.Remaining;
        return target;
    }

    return null;                                          // miss -> next router / 404
}
```

In CMS 12, registering `IPartialRouter` in DI is the whole registration — `PartialRouteHandler`
receives every registered router.

## Routing bare root-level slugs

`IPartialRouter` only runs once CMS content routing has matched a real content node and left a
remaining path segment. A slug directly under the start page (`/{slug}`, no parent page in the
URL) matches no child content, so content routing treats it as a miss and never reaches the
partial router at all — `RoutePartial` is never called, and the request 404s even though the index
resolves the slug fine. Catalog URLs nested under a real routable node (a category, a container
page) are not affected — the partial router only handles traversal *below* them.

Fix: hook `IContentUrlResolverEvents.ResolvingUrl` instead (or as well), and resolve there before
default routing runs:

```csharp
public sealed class SlugUrlResolverModule : IInitializableModule
{
    private IContentUrlResolverEvents? _events;
    private ISlugResolver? _resolver;
    private IContentLoader? _loader;

    public void Initialize(InitializationEngine context)
    {
        var services = context.Locate.Advanced;
        _events = services.GetInstance<IContentUrlResolverEvents>();
        _resolver = services.GetInstance<ISlugResolver>();
        _loader = services.GetInstance<IContentLoader>();
        _events.ResolvingUrl += OnResolvingUrl;
    }

    public void Uninitialize(InitializationEngine context)
    {
        if (_events is not null) _events.ResolvingUrl -= OnResolvingUrl;
    }

    private void OnResolvingUrl(object? sender, UrlResolverEventArgs e)
    {
        try
        {
            var ctx = e.Context;
            if (ctx.Content is not null) return;                          // already resolved
            if (_resolver is null || !_resolver.IsReady) return;

            var slug = ctx.RemainingPath?.Trim('/');
            if (string.IsNullOrEmpty(slug) || slug.Contains('/')) return;  // only single-segment slugs

            var culture = ctx.RequestedLanguage?.Name ?? "en";
            if (!_resolver.TryResolve(slug, culture, out var hit)) return;
            if (!_loader!.TryGet<IContent>(hit.ContentLink, out var content)) return;

            ctx.Content = content;
            ctx.RemainingPath = string.Empty;
            e.State = RoutingState.Done;
        }
        catch
        {
            // Never let a slug lookup break routing — fall through to default routing.
        }
    }
}
```

With `ctx.Content` set this way, the resolved content renders through its normal template (no
partial router involved), so `IPartialRouter` is only needed for slugs that appear *below* an
already-routable node.

## ContentId format

The adapter encodes `ContentReference` into the neutral `SlugEntry.ContentId` string via
`ContentIdCodec`: `"{link.ID}|{link.ProviderName}"` (empty provider segment for the default
provider). `ContentIdCodec.TryDecode` parses it back. You will not normally call this directly —
the resolver and event module do it for you — but it matters if you read `ContentId` values out of
a durable store directly (e.g. for a report).

## Keeping the index current

- **Content events** update the index incrementally as editors publish, move or delete.
- **Boot scan** repopulates the in-memory store at startup. Set
  `services.ConfigureCmsSlugs(o => o.BootScanOnStartup = false)` to skip it — useful on a dev
  machine with a large catalog, where scanning it on every start makes the site slow to come up.
  With it off, the index stays empty until you run **"Rebuild Slug Index"** or content events
  populate individual entries.
- **"Rebuild Slug Index" scheduled job** does a full rebuild. Run it once after deploying with a
  durable store, since a durable store is not boot-scanned.

Always check `IsReady` before trusting a miss: during the boot window the index is not yet
authoritative.

## Diagnostics endpoints

Opt-in, CMS 12 / ASP.NET Core only. Register explicitly:

```csharp
app.UseEndpoints(endpoints =>
{
    endpoints.CmsSlugsMapDiagnosticRoutes();   // default prefix "/cmsslugs"
    endpoints.MapContent();
});
```

Maps two `GET` endpoints under the prefix (default `/cmsslugs`):

- **`/status`** — JSON: `count`, `isReady`, `inProgress`, `processed`, `total`,
  `lastBuildStartedUtc`, `lastBuildCompletedUtc`, `lastBuildEntryCount`, `lastBuildSeconds`,
  `lastBuildDuration`, and — with `?slug=&culture=` — a `sample` resolve (`contentLink` + `data`).
- **`/routers`** — JSON array of the registered `IPartialRouter` type names, so you can confirm
  yours is wired up.

## Developer indicator

Opt-in, CMS 12 / ASP.NET Core only, intended for development. Injects a small live status badge
(like the Optimizely trial banner) into every HTML response and serves the status it polls:

```csharp
if (env.IsDevelopment())
    app.CmsSlugsDeveloperSetup(o => o.Corner = IndicatorCorner.BottomLeft);
```

Call early in the pipeline so it wraps the whole response. `CmsSlugsDeveloperOptions`:

- **`Corner`** (default `BottomRight`) — `BottomRight` / `BottomLeft` / `TopRight` / `TopLeft`.
- **`StatusPath`** (default `/__cmsslugs/status`) — the path the injected script polls and the
  middleware answers; change it if it collides with a real route.

The badge shows build progress, "ready (N)" in green, or "not ready" in red — a quick visual read
of index state during development, no server access required.

Full setup and a working harness site: <https://github.com/noelsefton/cmsslugs>.
