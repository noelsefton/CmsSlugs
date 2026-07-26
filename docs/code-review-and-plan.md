# CmsSlugs — Code Review & Next-Steps Plan

_Reviewed: 2026-06-28. Scope: entire repo (core, Optimizely adapter, MsSql + Redis providers, tests, build)._
_Build + tests confirmed green (17 passing) on 2026-06-28._

## Design decision (locked)

**Durable stores (MsSql/Redis) serve resolves directly from the store on the hot path. Nothing is cached in process.** The driving requirement: run on a dev laptop with minimal memory while scaling to the maximum number of products. Memory must stay roughly flat as the catalog grows, so a per-resolve round trip to SQL/Redis is the intended, accepted trade-off — not something to eliminate with an in-memory cache. The in-memory store stays only as the zero-infrastructure default for small sites.

Everything below is shaped by that decision: the goal is a **fast, indexed single-row round trip** and a **scalable rebuild**, not a local copy of the index.

## Verdict

The codebase matches the spec closely and is genuinely readable. The core in-memory store is the strongest part (atomic rebuild, collision-safe reverse map, clean normalization). Given the locked decision, the durable providers are architecturally right — the remaining work is (a) making `Rebuild` scale to 100k–1M rows, (b) keeping per-resolve latency low and the boot resilient, and (c) a proper test/benchmark harness. The test suite covers core well but nothing else yet.

---

## Findings by project

### CmsSlugs (core) — solid

- `InMemorySlugStore`: correct. Atomic rebuild, collision-safe detach/remove, reverse map maintained properly. Reference implementation for the contract suite below. (Not on the laptop-scale hot path, but still the default for small sites.)
- **Concurrency race (minor):** `Set`/`RemoveByContent` read `_state`, then `Rebuild` can swap `_state` between the read and write, so an incremental update landing mid-rebuild is lost. Tiny window, rare. Decide: lock, re-check the reference, or document "rebuild is authoritative." Add a concurrency test either way.
- `SlugEntry` does no null/empty validation on `Slug`/`ContentId`; a guard would catch bad sources early.
- `SlugKey.NormalizeSlug` preserves interior `/` (multi-segment slugs work) — confirm source and router agree on single-segment vs full-path keys.

### CmsSlugs.MsSql — right model, fix rebuild + boot

- **Per-resolve indexed select is the intended hot path** (consistent with the locked decision). `TryResolve` opens a `SqlConnection` per call — fine because ADO.NET connection pooling reuses the physical connection; the query is a single-row PK lookup. Keep it; just verify pooling is on (default) and the `(Culture, Slug)` PK is doing the seek. This is the latency to measure, not remove.
- **Constructor opens a DB connection** (`_hasData = Count > 0`). If SQL is down at boot, the DI singleton throws and the app won't start. Make readiness lazy (evaluate on first use / cache a short-lived check).
- **`Rebuild` is row-by-row `MERGE` in one transaction** — slow at 100k–1M and holds a long write lock. Switch to `SqlBulkCopy` into a staging table, then atomic swap (e.g. load staging → `BEGIN TRAN` delete+insert from staging, or table switch). This is the main scale fix here.
- **Multi-node `IsReady`:** `_hasData` only reflects this instance. If another node seeds the table, this node reads not-ready until it writes. For a shared store, base readiness on the table (cheap `EXISTS`), not the instance.
- `TableName` is `string.Format`-ed into SQL — config not user input, so OK; add an identifier guard/comment so it can't drift into an injection vector.

### CmsSlugs.Redis — right model, rebuild won't scale yet

- **Per-resolve HGETALL is the intended hot path** — fine; the multiplexer is shared, so it's one pipelined round trip. Measure it, keep it.
- **No pipelining on writes.** `Set` is ~4 sequential round trips; `Rebuild` of 100k entries ⇒ ~400k+ sequential round trips ⇒ minutes, and `EnumerateContentReverseKeys` adds an HGET per index member just to discover deletes. Use `IDatabase.CreateBatch`/pipelining (or a Lua script) to batch the clear and the load. This is the main scale fix here.
- **`Rebuild` is not atomic** — readers see a partially-cleared keyspace mid-rebuild. Prefer building under a temp prefix then swapping, or at minimum pipeline clear+load to shrink the window.
- Reserved-field (`contentId`) and reverse-set bookkeeping are correct.

### CmsSlugs.Optimizely.Cms12 — close, two gaps

- **Move doesn't re-index descendants.** `MovedContent` re-indexes only the moved node. Matters only if slugs are path-encoded; a non-issue if slugs are flat/product-only. Confirm and document.
- **`ContentIdCodec.Encode` throws on empty `ContentLink`**, and it's called directly in the event handlers — a malformed event throws on the event thread. Guard + log.
- Boot scan (fire-and-forget `Task.Run`, errors logged, resolver stays not-ready → Find fallback) is sound. Note: with a durable store, `RequiresBootScan` is false, so boot scan is a no-op and the store serves immediately from existing data — good fit for the laptop model.
- `ContentIdCodec` and `SlugResolver` are pure and trivially testable but currently untested.

### Build / packaging — fine

- Multi-targeting (`net472`/`net6.0` adapter, `netstandard2.0` libs, `net8.0` tests) is coherent; `net472` needs a Windows/Mono build host — keep in CI notes.
- Version `0.1.0`; still settle the spec's open decisions (name spelling, package-id availability, Optimizely-only vs multi-CMS) before publishing.

---

## Prioritized next steps

1. ~~Confirm baseline build + tests.~~ **Done — 17 passing.**
2. ~~Decide durable hot-path model.~~ **Done — stores serve resolves directly, no in-process cache, minimize memory.**
3. **Build the test/benchmark harness** (below) — the priority now, since it proves both correctness at scale and that laptop-resolve latency is acceptable.
4. **Fix the scale blockers the harness exposes:** Redis pipelined/atomic rebuild; SQL `SqlBulkCopy` rebuild; lazy SQL readiness.
5. **Close correctness gaps:** core rebuild/update race; adapter move-descendants + `Encode` guard.
6. **Add missing unit tests:** `ContentIdCodec`, `SlugResolver`, event module (NSubstitute).

---

## Plan: random product generator + scale test/benchmark suite

Goal: feed identical, reproducible, realistic data into all three stores; verify correctness at 100k–1M entries; prove memory stays flat for the durable stores; and measure per-resolve latency + rebuild time on a laptop.

### A. Shared data generator (new project `CmsSlugs.TestKit`, netstandard2.0)

Deterministic, **seeded** generator so every run and every store sees identical data. Dependency-light (a seeded `Random` + word lists; no Bogus needed) so benchmarks and integration tests share it.

- `SlugDataGenerator(int seed)` yielding `IEnumerable<SlugEntry>` lazily — **stream, never materialize 1M** (matters for the low-memory goal).
- Knobs: total count; cultures (en, en-gb, sv, de); % of contents with multiple slugs (alias URLs sharing a ContentId); % collisions (same slug+culture, different content) to exercise last-write-wins; Data-dictionary size (title/sku/price-as-string).
- Realistic slugs `"{adjective}-{noun}-{model}-{n}"`, plus some deep paths (`category/sub/slug`) to test interior-slash handling.
- ContentId in Optimizely wire format `"{id}|{provider}"` so data flows through `ContentIdCodec`.
- `KnownLookups` sample (a few thousand keys from the stream) so benchmarks resolve real hits plus a controlled miss rate.

### B. Scale + correctness tests (xUnit — `CmsSlugs.ScaleTests`)

Against `InMemorySlugStore` first (no infra):

- Rebuild N ∈ {10k, 100k, 1M}; assert `Count`, `IsReady`, spot-resolve known hits + known misses.
- Collision behavior at scale: assert winners resolve and `RemoveByContent(loser)` doesn't drop winners.
- **Concurrency test:** N reader threads resolving + 1 rebuild loop + 1 set/remove loop; assert no exceptions/torn reads; verify the rebuild-vs-update guarantee chosen in finding #core-race.

### C. Provider integration tests via Testcontainers (cross-platform CI)

- `CmsSlugs.MsSql.IntegrationTests`: Testcontainers `mssql`; run schema.sql; feed generator; assert resolve correctness, `RemoveByContent`, rebuild at 100k (surfaces row-by-row slowness), and **process memory stays flat vs N** (the laptop guarantee).
- `CmsSlugs.Redis.IntegrationTests`: Testcontainers `redis`; same matrix (surfaces the round-trip explosion + flat memory).
- One shared parameterized `[Theory]` contract suite over `ISlugStore` so in-memory/SQL/Redis are held to identical behavior — catches provider drift cheaply.

### D. Benchmarks (new console project `CmsSlugs.Benchmarks`, BenchmarkDotNet)

Kept out of xUnit (needs Release + its own runner).

- **Resolve latency/throughput** per store at N entries over the `KnownLookups` mix — the key number for "is this fast enough on a laptop?" Expect in-memory in ns, SQL/Redis network-bound; that gap is now an accepted, measured trade-off, not a defect.
- **Rebuild time vs N** per store — run before/after the bulk-copy + pipelining fixes to prove the win.
- **Working-set memory vs N** for the durable stores — demonstrate it stays flat (the whole point of the locked decision).
- `Set`/`RemoveByContent` single-op cost per store.

### E. Suggested order

Generator → in-memory scale + concurrency tests → shared contract suite → Testcontainers SQL/Redis (incl. flat-memory assertion) → benchmarks → apply provider fixes → re-run benchmarks.

### Libraries

xUnit + Shouldly + NSubstitute (in use), Testcontainers.MsSql / Testcontainers.Redis, BenchmarkDotNet. Generator stays dependency-free.

---

## Open questions for you

1. Are your Optimizely slugs flat (product-only) or path-encoded? (Determines whether the move-descendants gap is a real bug.)
2. Target scale to optimize for — realistic upper bound (100k? 1M?) — so benchmarks assert against meaningful thresholds.
