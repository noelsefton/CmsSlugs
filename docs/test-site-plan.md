# CmsSlugs — Optimizely Commerce test site plan

_2026-06-28. Goal: a real Optimizely CMS 12 + Customized Commerce 14 site that creates random
products via a scheduled job, so each CmsSlugs package can be exercised against an actual CMS/Commerce
database — rebuilding the index from real catalog content, not synthetic `SlugEntry` data._

## Boilerplate choice

Two viable starting points:

1. **Empty Commerce template (recommended)** — `dotnet new epi-commerce-empty`. Minimal CMS 12 +
   Commerce 14 site with no pre-built catalog, so our scheduled job is the *only* source of catalog
   content — clean, fully controlled, fast to stand up, no demo noise. Best fit for a focused CmsSlugs
   harness.
2. **Foundation / Mosey demo** — the full open-source reference site (CMS + Commerce Connect + Search
   & Navigation) with a real pre-populated fashion catalog. More realistic out of the box, but heavy
   and opinionated; its fixed content types and existing catalog add noise to a routing benchmark.
   Worth keeping as a secondary "realistic data" target later.

Go with **#1** for the harness. The scripts in `samples/` are written against a minimal site and are
catalog-type-agnostic enough to also drop into Foundation if you want the realistic pass.

### Scaffold commands (you run these — "start the boilerplate")

```bash
# One-time tooling
dotnet new install EPiServer.Templates
dotnet tool install EPiServer.Net.Cli --global --add-source https://nuget.optimizely.com/feed/packages.svc

# Create the site (separate folder; not under src/ to keep the package solution clean)
mkdir test-site && cd test-site
dotnet new epi-commerce-empty --name CmsSlugs.TestSite

# Create the CMS + Commerce databases (LocalDB on Windows is simplest)
dotnet-episerver create-cms-database CmsSlugs.TestSite/CmsSlugs.TestSite.csproj -S (localdb)\MSSQLLocalDB -E
dotnet-episerver create-commerce-database CmsSlugs.TestSite/CmsSlugs.TestSite.csproj -S (localdb)\MSSQLLocalDB -E
```

Verify the exact CLI flags against the template README — the create-database verbs and switches have
varied slightly across releases. Confirm it builds and the `/episerver` UI loads before wiring CmsSlugs.

## Repo layout after scaffolding

```
src/                         # the package solution (unchanged)
samples/CmsSlugs.TestKit/    # seeded generator (shared; add to src solution)
samples/TestSite/            # drop-in .cs files for the site
test-site/CmsSlugs.TestSite/ # YOUR scaffolded Commerce site
```

Keep the site out of `CmsSlugs.sln` so package CI stays SDK-only and cross-platform; the site needs
the Optimizely feed + a Windows/SQL environment.

## What you do vs. what I continue with

**You (scaffold step):**
1. Run the scaffold commands above; confirm the empty Commerce site builds and runs.
2. Create one catalog in Commerce admin (the job needs a catalog to put products under), or tell me and
   I'll add catalog creation to the job.
3. Reference the packages from the site: project-reference `CmsSlugs.Optimizely.Cms12` (and your chosen store
   package), and `samples/CmsSlugs.TestKit`.

**Me (continue after):**
4. Drop the `samples/TestSite/*.cs` files in, finalize the version-specific TODOs against the
   scaffolded package versions: the catalog create/save calls in the job, the per-language
   `RouteSegment` reads in `CatalogSlugSource`, and the partial-router registration call in
   `CmsSlugsHarnessConfiguration`.
5. Wire `CmsSlugsLog.OnWarning` to the site logger; confirm the event module fires on Commerce
   publish/move/delete (spec §9 — confirm `IContentEvents` covers catalog content here).
6. Add an admin/diagnostics endpoint reporting `store.Count`, `IsReady`, and a sample resolve, so a
   rebuild can be validated from the browser.

## End-to-end test loop (the payoff)

1. **Generate Random Products** job → seeds the real catalog (10k → 100k → 1M).
2. Select the store in `CmsSlugsHarnessConfiguration` (in-memory / SQL / Redis).
3. **Rebuild Slug Index** job → `store.Rebuild(source.GetAll())` over the *real* catalog. Time it.
   (This is where the Redis round-trip and SQL row-by-row rebuild issues from the code review show up
   under real conditions — exactly what we want to measure and then fix.)
4. Request product URLs → resolved via CmsSlugs (no Find). Measure resolve latency and process memory
   per store; confirm durable-store memory stays flat as the catalog grows (the locked design goal).
5. Edit/move/unpublish a product → confirm incremental update keeps the index correct (no ghost slugs).

## How this complements the unit/scale plan

`docs/code-review-and-plan.md` covers fast, infra-light tests against the stores directly (xUnit scale
tests, Testcontainers, BenchmarkDotNet) using the same `RandomCatalogData` generator. This test site
adds the **realistic, full-stack** path: rebuild from a genuine Commerce database through the real
`ISlugSource` + event module + partial router. Run the unit/scale suite for fast iteration; run the
site for end-to-end confidence and per-store latency/memory numbers on a laptop.

## Open questions (unchanged)
1. Flat vs path-encoded slugs? (The job sets single-segment `RouteSegment`; confirm that matches your real routing.)
2. Upper-bound product count to optimize for (100k? 1M?) for meaningful thresholds.
