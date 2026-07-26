# CmsSlugs — Specification

A NuGet package family that replaces an Optimizely Find query in an `IPartialRouter`
with a fast, in-memory `(slug, culture) -> content` lookup, populated on boot and kept
fresh on publish. Designed CMS-neutral at the core so other CMSs and storage backends
can plug in, but deliberately **concrete and readable** — not a generic index engine.

---

## 1. Problem statement

Current setup: Optimizely CMS 12 + Commerce. URLs of the form `/path/slug` are resolved
by an `IPartialRouter` that runs an Optimizely **Find** query on the slug to locate the
product, then routes to it. Find on the hot path adds latency and cost.

Goal: resolve a slug to content via an in-memory map (microsecond lookup, no Find),
built at startup and updated as content changes.

---

## 2. Goals and non-goals

**Goals**
- Exact-match resolve of `(slug, culture)` to a content identity, with no Find call.
- Optional extra data carried alongside each slug (e.g. redirect flags, a title).
- Pluggable storage (in-memory by default; SQL Server or Redis for durability/scale).
- CMS-neutral core so a future Umbraco adapter can reuse it.
- Code a single developer can read top to bottom.

**Non-goals**
- Not a query engine. It answers "content for this exact slug", O(1). Range/multi-field
  queries stay in Find/SQL.
- No generic value-type parameters, no pluggable codecs, no definition-builder layer.
  (These were explored and rejected — see Section 12.)

---

## 3. Package family

Two independent axes — **where slugs come from** (CMS adapter) and **where the index
lives** (storage provider) — meeting at a shared core.

```
CmsSlugs                       core: contracts + in-memory store + key normalization
├─ CmsSlugs.Optimizely.Cms12   CMS adapter: source, events, scheduled job, resolver, id translation
├─ CmsSlugs.Umbraco            CMS adapter (future)
├─ CmsSlugs.MsSql              storage provider: ISlugStore over SQL Server
└─ CmsSlugs.Redis              storage provider: ISlugStore over Redis
```

**Dependency rules (strict):**
- Every adapter and provider references **core only**.
- A CMS adapter never references a storage provider, and vice versa. They agree solely
  through core's contracts. That independence is the reason core exists.
- A consumer composes one CMS adapter + (optionally) one storage provider, e.g.
  `CmsSlugs.Optimizely.Cms12` + `CmsSlugs.Redis`. With no storage provider installed,
  the core's in-memory store is used.

**`CmsSlugs` (core) is a transitive dependency, not a direct install.** Nobody
installs it alone; it arrives when an adapter is installed. It carries the contracts, the
in-memory default store, and key normalization — nothing else.

**Rejected:** a separate `CmsSlugs.Abstractions` (interfaces-only) package. Overkill
at this size; contracts + in-memory live together in core. Revisit only if a third party
needs to implement a provider against interfaces without the in-memory dependency.

---

## 4. Core concepts

### 4.1 SlugEntry

The unit of the index. CMS-neutral.

```csharp
public sealed record SlugEntry(
    string Slug,
    string Culture,
    string ContentId,                              // neutral identity (see 4.2)
    IReadOnlyDictionary<string, string>? Data);    // optional extra data (see 4.3)
```

One entry per `(slug, culture)`. Multiple slugs pointing at the same content are multiple
entries sharing a `ContentId`.

### 4.2 ContentId — a neutral string, not a generic type

The thing a slug points to is a **string** `ContentId`, not `ContentReference` and not a
generic `TId`.

- Core cannot reference `ContentReference`: it is Optimizely's type, and pulling it into
  core would drag EPiServer into the Umbraco package.
- It is not generic (`SlugEntry<TId>`) **on purpose**. Storage providers (SQL, Redis)
  cross a serialization boundary; a non-string `TId` would force core to define an
  `ISlugIdCodec<TId>` and thread `<TId>` through every type and package — exactly the
  abstraction that made an earlier design unreadable. A string is the honest wire format
  at a persistence boundary (as with URLs, headers, primary keys).
- "The implementation defines what's stored" is still satisfied — the adapter **encodes**
  its identity into the string at the edge. The Optimizely adapter uses
  `link.ID + "|" + (provider ?? "")` out and parses it back; Umbraco would use its GUID.

### 4.3 Data — string-to-string only

Extra data rides along with the entry and is returned on resolve. It is **not indexed**
(you look up by slug+culture; `Data` just comes back).

- Values are **strings only** (`Dictionary<string,string>`). This keeps all three stores
  trivially serializable.
- Arbitrary object values are **rejected** — they reintroduce real serialization (the tax
  we cut). Consumers format/parse richer types (dates, numbers) at the edge.

### 4.4 Key normalization

Lookup key = a composite of culture + slug, built by one shared normalizer so reads and
writes always agree.

- Normalize: trim, trim leading/trailing `/`, lower-case (invariant).
- Compose: `"{culture}|{normalizedSlug}"`.
- All store reads and writes route through this; it is the only place the key format lives.

---

## 5. Core contract: ISlugStore

Implemented by the in-memory store (core) and by each storage provider. **Synchronous**,
because `IPartialRouter` is synchronous and a sync-over-async hop on the hot path is to be
avoided.

```csharp
public interface ISlugStore
{
    bool IsReady { get; }            // false => router should fall back to Find
    long Count { get; }
    bool RequiresBootScan { get; }   // true for in-memory (rebuilt each start); false for durable stores

    bool TryResolve(string slug, string culture, out SlugEntry entry);
    void Set(SlugEntry entry);       // upsert one (slug, culture)
    void RemoveByContent(string contentId);  // remove every slug pointing at this content
    void Rebuild(IEnumerable<SlugEntry> entries);  // full replace; marks ready
}
```

Semantics:
- **TryResolve** — hot path. Returns the whole `SlugEntry` so the caller gets `ContentId`
  plus `Data`. Miss => caller falls back.
- **Set** — add/overwrite a single mapping.
- **RemoveByContent** — uses a reverse map (contentId -> keys) so a content's slugs are
  cleared cleanly. Called before re-`Set` on change, so slug changes leave no ghost entry,
  and unpublish (no entries produced) simply removes.
- **Rebuild** — full replacement, atomic.
- **Collisions** (two contents, same slug+culture): last write wins, logged as a warning.

---

## 6. In-memory store (core)

The default `ISlugStore`, used when no storage provider is installed.

- Forward map `key -> SlugEntry` (concurrent dictionary).
- Reverse map `contentId -> set<key>` for clean re-index and removal.
- Forward entries track their owning `contentId`, so removing content A never deletes a
  key that content B has since re-claimed (collision-safe).
- **Rebuild swaps the whole state atomically** (build fresh, publish the reference), so
  readers never observe a half-built index.
- `RequiresBootScan = true`: memory is empty on every start, so it is populated at boot.

---

## 7. Storage providers

All implement `ISlugStore`. The lookup is always by `(slug, culture)`; `Data` is stored
denormalized with the row/record and round-tripped whole.

### 7.1 In-memory (core) — Section 6. No serialization.

### 7.2 CmsSlugs.MsSql

A single table; `Data` as a **JSON column** (chosen over a child table).

```
CREATE TABLE CmsSlugsEntries (
    Culture    NVARCHAR(16)  NOT NULL,
    Slug       NVARCHAR(400) NOT NULL,
    ContentId  NVARCHAR(128) NOT NULL,
    Data       NVARCHAR(MAX) NULL,        -- JSON: {"title":"...","sku":"..."}
    CONSTRAINT PK_CmsSlugsEntries PRIMARY KEY (Culture, Slug)
);
CREATE INDEX IX_CmsSlugsEntries_Content ON CmsSlugsEntries (ContentId);
```

- Resolve = one indexed single-row select; deserialize `Data` JSON into the dictionary.
- One row per slug, written/read whole. `ISJSON`/`JSON_VALUE` available if ever needed,
  but the access pattern is "give me the whole entry by slug", so the blob suffices.
- **Rejected:** a relational `SlugData(Culture, Slug, Name, Value)` child table — a join or
  second query per resolve, multi-row writes, and only justified if querying *by* a data
  field, which we never do.
- Durable: `RequiresBootScan = false`. Populated by the scheduled job; reads served from
  SQL (a bounded in-process cache may be added if profiling shows hot-path SQL latency).

### 7.3 CmsSlugs.Redis

A **hash per slug**.

```
HSET slug:{culture}:{slug}  contentId "123|catalog"  title "Blue Widget"  sku "BW-1"
```

- Resolve = `HGETALL`; `contentId` field is the identity, the remaining fields are the
  `Data` dictionary. Human-readable keyspace, no serialization format to invent.
- Durable: `RequiresBootScan = false`. Populated by the scheduled job.
- (Optional) a reverse set `content:{contentId} -> {keys}` to support `RemoveByContent`
  without scanning.

---

## 8. CmsSlugs.Optimizely.Cms12 (CMS adapter)

Bridges Optimizely to core. References core only.

**Source (consumer-implemented).** Enumerate slugs for a full rebuild, and produce the
slugs for one changed content. Reuse the existing slug-building logic. Shape:
```csharp
public interface ISlugSource
{
    IEnumerable<SlugEntry> GetAll();                  // for rebuild (stream it)
    IEnumerable<SlugEntry> GetForContent(IContent c); // incremental; empty => not routable
}
```
The adapter sets `ContentId = link.ID + "|" + (link.ProviderName ?? "")`.

**Event module** (`IInitializableModule`) — subscribes to `IContentEvents`:
`PublishedContent`, `MovedContent`, `DeletedContent`. On change: `RemoveByContent(contentId)`
then `Set(...)` for each produced entry. Empty result on publish = unpublished/not routable,
so it stays removed.

**Scheduled job** (`ScheduledJobBase`, `[ScheduledPlugIn]`) — "Rebuild Slug Index": calls
`store.Rebuild(source.GetAll())`. Primary population path for durable stores (run once
after deploy to seed); a manual refresh for in-memory.

**Boot loader** (`IHostedService`) — if `store.RequiresBootScan`, populate in-memory from
the source off the request thread. Durable stores: no-op.

**Resolver** (injected into the `IPartialRouter`):
```csharp
if (!resolver.IsReady) return ResolveViaFind(slug, culture);     // boot window / empty store
if (resolver.TryResolve(slug, culture, out var target))          // target = ContentReference (+ data)
    return contentLoader.Get<CatalogContentBase>(target.ContentLink, culture);
return null;                                                      // miss -> 404 or Find
```
The resolver wraps `ISlugStore`, builds the key, and translates `ContentId -> ContentReference`
(parse `"id|provider"`). It exposes `Data` to the router for redirect logic etc.

---

## 9. Operational concerns

- **Boot window**: `IsReady` is false until populated (and for durable stores, until the
  table/keyspace has data). Always keep the Find fallback for that window.
- **Multi-server**: in-memory holds a copy per node and depends on content events
  propagating cluster-wide (Azure Service Bus event provider on DXP). Durable stores
  (MsSql/Redis) are shared, so reads are coherent across nodes.
- **Slug change / unpublish**: handled by `RemoveByContent` before `Set`, plus the reverse
  map — no ghost entries.
- **Commerce events**: confirm `IContentEvents` fires for catalog (Commerce) content in the
  target solution; the low-level price/inventory broadcaster is irrelevant here.
- **Collisions**: last write wins, logged.

---

## 10. Extensibility

- **Add extra data**: put more string keys in the `Data` dictionary. No code change to the
  stores or core contract.
- **Add a CMS**: new `CmsSlugs.<Cms>` adapter implementing the source + change hook +
  resolver + id encoding. References core only.
- **Add a store**: new `CmsSlugs.<Store>` implementing `ISlugStore`. References core
  only. Decide how it persists `Data` (JSON column, hash fields, etc.).

---

## 11. Testing strategy

- **Core in-memory store**: pure unit tests, no infrastructure — collision, slug-change
  leaves-no-ghost, rebuild atomic swap, remove-by-content.
- **MsSql provider**: integration tests against real SQL Server via LocalDB (Windows dev)
  or Testcontainers (CI/cross-platform).
- **Redis provider**: integration tests via a Redis Testcontainer or local instance.
- **Optimizely adapter**: mock `IContentEvents` / `IContentLoader` and assert the event
  module's remove-then-set behaviour and id translation. The source is consumer code.

**Libraries (2026):**
- Framework: **xUnit** (v2 on net6; xUnit v3 and TUnit are .NET 8+ only).
- Mocking: **NSubstitute** (clean; avoids Moq's SponsorLink baggage).
- Assertions: **AwesomeAssertions** or **Shouldly** — FluentAssertions v8 requires a paid
  commercial license; v7 is the last Apache 2.0 release.

---

## 12. Rejected approaches (guardrails)

Kept here so the design doesn't drift back.

- **DB-as-persistence-behind-memory** (full map still resident): does not reduce RAM.
- **EF Core persistence layer**: dropped; storage is its own provider package.
- **Generic keyed-index engine** (`IKeyedIndexStore<TValue>`, value codecs,
  `IndexDefinition` builder, multi-store matrix): too abstract; not readable. The decisive
  lesson — a focused, concrete slug API beats a general framework here.
- **Generic `TId`**: forces an id codec at the storage boundary and smears `<TId>` through
  every package. Use a neutral string id instead.
- **Arbitrary-object `Data` values**: reintroduces serialization. Strings only.
- **Relational child table for `Data`**: join/second query per resolve for no benefit.

---

## 13. Open decisions

1. **Optimizely-only vs multi-CMS.** This spec assumes multi-CMS (the stated package
   list includes Umbraco), which is what justifies the neutral string id and the core
   package. If Optimizely is the only target ever shipped, collapse core into
   the adapter, store `ContentReference` directly, and drop the neutral id
   entirely — simpler and more readable. **Decide before publishing package IDs.**
2. **Name spelling.** "CmsSlugs" (current) vs "CmsSlugs". Juggernaut has no `gh`,
   so the current spelling may read as a typo on NuGet. Deliberate choice needed.
3. ~~**Package id**~~ **Decided**: `CmsSlugs.Optimizely.Cms12` — one adapter package per CMS
   major, so the supported CMS generation is visible in the id and each can move at its own
   pace. The `net472`/CMS 11 target was dropped; a CMS 11 adapter, if ever needed, ships as
   `CmsSlugs.Optimizely.Cms11` from the same source tree (hence the `#if NET6_0_OR_GREATER`
   guards on the ASP.NET Core-only code). Spell the product with a **z** — discoverability
   depends on matching the real product name.
4. **Core target framework**: consider `netstandard2.0` for the core to maximise reuse
   across CMS adapters/runtimes; adapters target what their CMS needs (Optimizely => net6.0).
5. Check chosen names are free on nuget.org and as a GitHub org/repo before committing.
