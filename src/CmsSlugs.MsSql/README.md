# CmsSlugs.MsSql

SQL Server storage provider for [CmsSlugs](https://github.com/noelsefton/cmsslugs): a durable
`ISlugStore` backed by a single table, with the entry's `Data` held in a JSON column.

Install it alongside a CMS adapter (e.g. `CmsSlugs.Optimizely.Cms12`); it replaces the core's
in-memory store. Register **one** storage provider — this or `CmsSlugs.Redis`, not both.

```bash
dotnet add package CmsSlugs.MsSql
```

## Create the table

The package ships `schema.sql` at its root (and under `contentFiles/any/any/`). Run it once against
the target database before first use — the provider does not create the table itself. You can also
read it in the repo:
<https://github.com/noelsefton/cmsslugs/blob/main/src/CmsSlugs.MsSql/schema.sql>.

## Register

```csharp
services.AddCmsSlugs();                             // from your CMS adapter package
services.AddCmsSlugsSqlServer(connectionString);
```

Or with options, to override the table name (default `dbo.CmsSlugsEntries`):

```csharp
services.AddCmsSlugsSqlServer(o =>
{
    o.ConnectionString = connectionString;
    o.TableName        = "dbo.CmsSlugsEntries";
});
```

## After deploy

A durable store survives restarts, so it is **not** repopulated by the boot scan. Run the CMS
adapter's **"Rebuild Slug Index"** scheduled job once after the first deploy to seed it; incremental
content events keep it current from then on. Until it holds entries, the store reports
`IsReady = false` and your router should fall through to its existing routing.

Note that indexed lookups (`store[i]`, used only by diagnostics) page via `OFFSET`/`FETCH` on
`(Culture, Slug)` — one query per access, not the hot path (`TryResolve` is a single indexed select
and is unaffected).

Full setup and examples: <https://github.com/noelsefton/cmsslugs>.
