namespace CmsSlugs.Optimizely.Cms12;

/// <summary>
/// Tunables for a full index build. Override by registering a configured instance (e.g. bound from
/// appsettings) or via <c>AddCmsSlugs(o =&gt; ...)</c>. Read by <see cref="SlugIndexBuilder"/>.
/// </summary>
public sealed class SlugIndexOptions
{
    /// <summary>
    /// Worker threads used to fan the per-item reads of a full build run by the "Rebuild Slug Index"
    /// job. 0 (default) means one per logical processor (<see cref="System.Environment.ProcessorCount"/>).
    /// The startup boot scan uses <see cref="BootScanMaxDegreeOfParallelism"/> instead.
    ///
    /// Guidance: catalog reads are I/O-bound (SQL / cache), so threads spend time waiting — a value
    /// ABOVE the core count usually helps. Start at 0 (auto); if the box and database have headroom,
    /// try 2x–4x the core count. Don't go far past that: every worker holds a DB connection, so keep
    /// it under the SQL connection-pool limit (default 100) and watch database CPU — beyond the
    /// database's throughput more threads only add contention and can cause pool-timeout errors.
    /// A sensible practical ceiling for a single SQL Server is ~16–32.
    /// </summary>
    public int MaxDegreeOfParallelism { get; set; } = 0;

    /// <summary>
    /// Whether the in-memory store's boot scan runs automatically at startup (default
    /// <c>true</c>). Set to <c>false</c> to skip it — e.g. on a dev machine with a large
    /// catalog, where scanning the whole catalog on every start makes the site slow to
    /// become responsive. While disabled the index stays empty (<see cref="ISlugResolver.IsReady"/>
    /// false, so the router falls through to its existing routing) until you run the
    /// "Rebuild Slug Index" scheduled job, or content events populate individual entries as
    /// they publish. Only affects stores where <see cref="ISlugStore.RequiresBootScan"/> is
    /// true; durable stores are never boot-scanned.
    /// </summary>
    public bool BootScanOnStartup { get; set; } = true;

    /// <summary>
    /// Worker threads used by the startup boot scan. 0 (default) means a quarter of the logical
    /// processors, at least one. Deliberately lower than <see cref="MaxDegreeOfParallelism"/>: the
    /// boot scan runs while the site is starting and serving its first requests, so it should
    /// leave the database and CPU to them. Workers are dedicated below-normal-priority threads,
    /// never thread-pool threads, so the scan cannot starve request handling of threads.
    /// </summary>
    public int BootScanMaxDegreeOfParallelism { get; set; } = 0;

    /// <summary>
    /// How long to wait after initialization completes before the boot scan starts (default
    /// zero). A short delay lets the site warm up and answer its first requests before the scan
    /// begins competing for the database. The index stays not-ready until the scan finishes.
    /// </summary>
    public TimeSpan BootScanDelay { get; set; } = TimeSpan.Zero;
}
