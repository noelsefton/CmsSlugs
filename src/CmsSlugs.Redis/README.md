# CmsSlugs.Redis

Redis storage provider for [CmsSlugs](https://github.com/noelsefton/cmsslugs): a durable
`ISlugStore` using a hash per slug, plus a reverse set so `RemoveByContent` can drop every slug
pointing at one content item without scanning.

Install it alongside a CMS adapter (e.g. `CmsSlugs.Optimizely.Cms12`); it replaces the core's
in-memory store. Register exactly **one** storage provider. (A SQL Server provider,
`CmsSlugs.MsSql`, exists in the repository but is not yet published.)

```bash
dotnet add package CmsSlugs.Redis
```

## Register

```csharp
services.AddCmsSlugs();                          // from your CMS adapter package
services.AddCmsSlugsRedis("localhost:6379");     // StackExchange.Redis configuration string
```

To share an existing multiplexer, or to change the key namespace (default `slug:`):

```csharp
services.AddCmsSlugsRedis(connectionMultiplexer, o => o.KeyPrefix = "cmsslugs:");
```

## After deploy

A durable store survives restarts, so it is **not** repopulated by the boot scan. Run the CMS
adapter's **"Rebuild Slug Index"** scheduled job once after the first deploy to seed it; incremental
content events keep it current from then on. Until it holds entries, the store reports
`IsReady = false` and your router should fall through to its existing routing.

Note that indexed lookups (`store[i]`, used only by diagnostics) are O(N) here because the Redis key
set is unordered — the hot-path `TryResolve` is unaffected.

Full setup and examples: <https://github.com/noelsefton/cmsslugs>.
