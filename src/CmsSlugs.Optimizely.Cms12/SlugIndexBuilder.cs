using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EPiServer.Logging;

namespace CmsSlugs.Optimizely.Cms12;

/// <summary>
/// The default <see cref="ISlugIndexBuilder"/>. Populates an <see cref="ISlugStore"/> from an
/// <see cref="ISlugSource"/> and records progress on <see cref="SlugIndexDiagnostics"/>. The
/// per-content reads (the slow part on a large catalog) are fanned across dedicated
/// below-normal-priority worker threads (never the shared thread pool, which the site needs for
/// requests) and collected, then handed to a single atomic <see cref="ISlugStore.Rebuild"/>. All
/// threading lives here, in the package — sources supply data only.
/// </summary>
public sealed class SlugIndexBuilder : ISlugIndexBuilder
{
    private static readonly ILogger Log = LogManager.GetLogger(typeof(SlugIndexBuilder));

    // How often the progress reporter writes a line while a build is running.
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(5);

    // A single item that takes longer than this to resolve is logged on its own.
    private static readonly TimeSpan SlowItemThreshold = TimeSpan.FromSeconds(2);

    // How often queued items are written to an incremental store while a build is running.
    private static readonly TimeSpan StoreWriteInterval = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public void Rebuild(
        ISlugStore store,
        ISlugSource source,
        SlugIndexDiagnostics diagnostics,
        SlugIndexOptions? options = null,
        Func<bool>? stopRequested = null)
    {
        options ??= new SlugIndexOptions();
        var build = Stopwatch.StartNew();

        Log.Information($"CmsSlugs rebuild starting: source {source.GetType().FullName}, store {store.GetType().FullName}, thread {Environment.CurrentManagedThreadId}, {ThreadPoolSnapshot()}.");

        // Mark in-progress before listing so status never briefly reads idle/0, then set the
        // denominator once the (cheap) listing is done and load each item in parallel.
        diagnostics.MarkStarted();
        var listing = Stopwatch.StartNew();
        var links = source.GetContentLinks().ToList();
        diagnostics.SetTotal(links.Count);

        Log.Information($"CmsSlugs rebuild: listed {links.Count:N0} items in {listing.Elapsed.TotalSeconds:0.###}s.");

        // A durable store that takes a rebuild incrementally is written to as each item is read, so an
        // interrupted rebuild keeps what it has written. Any other store gets everything in one atomic
        // Rebuild at the end, so collect the entries for that.
        var incrementalStore = store as IIncrementalRebuildSlugStore;
        var entries = new ConcurrentBag<SlugEntry>();
        var seenContentIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var pendingWrites = new ConcurrentQueue<(string[] ContentIds, List<SlugEntry> Entries)>();
        long entryCount = 0;

        Log.Information(incrementalStore is not null
            ? $"CmsSlugs rebuild: writing to the store in batches every {StoreWriteInterval.TotalSeconds:0}s as items are read; content not seen is removed only if the whole run completes."
            : "CmsSlugs rebuild: collecting entries for one atomic store rebuild at the end.");

        // A source that can never be read concurrently is scanned serially; otherwise honour the
        // configured degree (0 => processor count).
        var maxDop = !source.SupportsConcurrentResolve
            ? 1
            : options.MaxDegreeOfParallelism > 0
                ? options.MaxDegreeOfParallelism
                : Environment.ProcessorCount;

        Log.Information($"CmsSlugs rebuild: {maxDop} worker(s) (MaxDegreeOfParallelism option {options.MaxDegreeOfParallelism}, {Environment.ProcessorCount} logical processors, source supports concurrent resolve: {source.SupportsConcurrentResolve}).");

        // Reading a cold, lazily-built shared cache (e.g. Commerce catalog metadata) from many
        // threads at once corrupts a non-concurrent collection. Prime it once on this thread before
        // fanning out so the parallel pass only reads it.
        if (maxDop > 1)
        {
            var warmUp = Stopwatch.StartNew();
            source.WarmUp();
            Log.Information($"CmsSlugs rebuild: warm-up took {warmUp.Elapsed.TotalSeconds:0.###}s.");
        }

        // Never start more workers than there are items to read.
        var workerCount = Math.Max(1, Math.Min(maxDop, links.Count));
        var activeWorkers = 0;
        var slowItems = 0;
        var nextIndex = -1;
        var stopped = 0;
        var failures = new ConcurrentQueue<Exception>();
        var scan = Stopwatch.StartNew();

        // Progress is written from a dedicated thread rather than a thread-pool timer, so the log
        // keeps ticking even if the workers have starved the thread pool.
        using var scanFinished = new ManualResetEventSlim(false);
        var reporter = new Thread(() =>
        {
            while (!scanFinished.Wait(ProgressInterval))
            {
                LogProgress(diagnostics, Interlocked.Read(ref entryCount), scan.Elapsed, Volatile.Read(ref activeWorkers), Volatile.Read(ref slowItems));
            }
        })
        {
            IsBackground = true,
            Name = "CmsSlugs rebuild progress"
        };
        reporter.Start();

        // Each worker takes the next unread item until the list is exhausted, a stop is requested
        // or another worker has failed (the first failure stops the build, as Parallel.ForEach did).
        void Work()
        {
            while (Volatile.Read(ref stopped) == 0)
            {
                if (stopRequested?.Invoke() == true)
                {
                    Interlocked.Exchange(ref stopped, 1);
                    return;
                }

                var index = Interlocked.Increment(ref nextIndex);
                if (index >= links.Count)
                {
                    return;
                }

                var link = links[index];
                Interlocked.Increment(ref activeWorkers);
                var item = Stopwatch.StartNew();
                var itemEntries = 0;

                try
                {
                    var resolved = source.Resolve(link).ToList();
                    itemEntries = resolved.Count;

                    if (incrementalStore is not null)
                    {
                        // Queue this content's slugs (including none, when it is no longer routable)
                        // for the next batch write, and remember it was seen so the clean-up keeps it.
                        var contentIds = resolved
                            .Select(entry => entry.ContentId)
                            .Append(ContentIdCodec.Encode(link))
                            .Distinct(StringComparer.Ordinal)
                            .ToArray();

                        foreach (var contentId in contentIds)
                        {
                            seenContentIds.TryAdd(contentId, 0);
                        }

                        pendingWrites.Enqueue((contentIds, resolved));
                    }
                    else
                    {
                        foreach (var entry in resolved)
                        {
                            entries.Add(entry);
                        }
                    }

                    Interlocked.Add(ref entryCount, itemEntries);
                }
                catch (Exception ex)
                {
                    Log.Error($"CmsSlugs rebuild: resolving {link} failed after {item.Elapsed.TotalSeconds:0.###}s on thread {Environment.CurrentManagedThreadId}.", ex);
                    failures.Enqueue(ex);
                    Interlocked.Exchange(ref stopped, 1);
                    return;
                }
                finally
                {
                    Interlocked.Decrement(ref activeWorkers);
                }

                if (item.Elapsed > SlowItemThreshold)
                {
                    Interlocked.Increment(ref slowItems);
                    Log.Warning($"CmsSlugs rebuild: slow item {link} took {item.Elapsed.TotalSeconds:0.###}s ({itemEntries} entries) on thread {Environment.CurrentManagedThreadId}.");
                }

                diagnostics.ReportProgress();
            }
        }

        // Dedicated below-normal-priority threads rather than the thread pool, so a long build never
        // takes the threads (or the CPU) that request handling needs.
        var workers = Enumerable.Range(1, workerCount)
            .Select(number => new Thread(Work)
            {
                IsBackground = true,
                Name = $"CmsSlugs rebuild worker {number}",
                Priority = ThreadPriority.BelowNormal
            })
            .ToList();

        // Writes everything queued so far to the incremental store as one batch.
        void FlushPendingWrites()
        {
            var contentIds = new HashSet<string>(StringComparer.Ordinal);
            var batchEntries = new List<SlugEntry>();
            var items = 0;

            while (pendingWrites.TryDequeue(out var pending))
            {
                contentIds.UnionWith(pending.ContentIds);
                batchEntries.AddRange(pending.Entries);
                items++;
            }

            if (items == 0)
            {
                return;
            }

            var write = Stopwatch.StartNew();
            incrementalStore!.ReplaceContent(contentIds, batchEntries);
            Log.Information($"CmsSlugs rebuild: wrote a batch of {items:N0} item(s), {batchEntries.Count:N0} entries, to the store in {write.Elapsed.TotalSeconds:0.###}s.");
        }

        // One writer thread flushes the queue every StoreWriteInterval, then once more after the
        // workers finish. A failed write stops the workers, as a failed read does.
        Thread? writer = null;
        if (incrementalStore is not null)
        {
            writer = new Thread(() =>
            {
                try
                {
                    while (!scanFinished.Wait(StoreWriteInterval))
                    {
                        FlushPendingWrites();
                    }

                    FlushPendingWrites();
                }
                catch (Exception ex)
                {
                    Log.Error("CmsSlugs rebuild: writing a batch to the store failed.", ex);
                    failures.Enqueue(ex);
                    Interlocked.Exchange(ref stopped, 1);
                }
            })
            {
                IsBackground = true,
                Name = "CmsSlugs rebuild writer"
            };
        }

        try
        {
            // Start the threads without the caller's execution context. A new thread otherwise
            // inherits it, including any ambient database connection context (e.g. the scheduled
            // job's), and every worker then reads through that one connection at the same time,
            // which fails with "Invalid attempt to call Read when reader is closed".
            using (ExecutionContext.SuppressFlow())
            {
                writer?.Start();

                foreach (var worker in workers)
                {
                    worker.Start();
                }
            }

            foreach (var worker in workers)
            {
                worker.Join();
            }
        }
        finally
        {
            // Signals the reporter to stop and the writer to make its final flush.
            scanFinished.Set();
            reporter.Join();
            writer?.Join();
        }

        if (!failures.IsEmpty)
        {
            var failure = new AggregateException(failures);
            Log.Error($"CmsSlugs rebuild aborted after {build.Elapsed.TotalSeconds:0.###}s with {diagnostics.Processed:N0} of {links.Count:N0} items read.", failure);
            throw failure;
        }

        var readEverything = Volatile.Read(ref stopped) == 0 && diagnostics.Processed >= links.Count;

        if (!readEverything)
        {
            Log.Information($"CmsSlugs rebuild: stop requested; {diagnostics.Processed:N0} of {links.Count:N0} items were read before stopping.");
        }

        Log.Information($"CmsSlugs rebuild: read {diagnostics.Processed:N0} of {links.Count:N0} items in {scan.Elapsed.TotalSeconds:0.###}s, {Interlocked.Read(ref entryCount):N0} entries, {slowItems:N0} slow item(s), {ThreadPoolSnapshot()}.");

        var indexing = Stopwatch.StartNew();

        if (incrementalStore is not null)
        {
            // Everything read is already in the store. Drop content that no longer exists, but only
            // after a complete run: a partial run hasn't seen everything, so it must not delete.
            if (readEverything)
            {
                var removed = incrementalStore.RemoveContentNotIn(new HashSet<string>(seenContentIds.Keys, StringComparer.Ordinal));
                Log.Information($"CmsSlugs rebuild: removed {removed:N0} stale entr{(removed == 1 ? "y" : "ies")} for content no longer listed.");
            }
            else
            {
                Log.Information("CmsSlugs rebuild: stopped early, so stale entries are kept until a complete run removes them.");
            }
        }
        else
        {
            // Indexing is cheap (dictionary inserts) and stays a single atomic swap, so readers never
            // observe a half-built index and last-write-wins collision handling is unaffected.
            store.Rebuild(entries);
        }

        diagnostics.MarkCompleted(store.Count);

        Log.Information($"CmsSlugs rebuild complete: {store.Count:N0} entries in the index; final store step took {indexing.Elapsed.TotalSeconds:0.###}s; total {build.Elapsed.TotalSeconds:0.###}s.");
    }

    private static void LogProgress(SlugIndexDiagnostics diagnostics, long entryCount, TimeSpan elapsed, int activeWorkers, int slowItems)
    {
        var processed = diagnostics.Processed;
        var total = diagnostics.Total;
        var rate = elapsed.TotalSeconds > 0 ? processed / elapsed.TotalSeconds : 0;
        var percent = total > 0 ? processed * 100.0 / total : 0;
        var remaining = rate > 0 && total > processed
            ? $"{(total - processed) / rate:0}s"
            : "unknown";

        Log.Information($"CmsSlugs rebuild progress: {processed:N0} of {total:N0} items ({percent:0.#}%) after {elapsed.TotalSeconds:0}s, {rate:0.#} items/s, about {remaining} left, {entryCount:N0} entries, {activeWorkers} worker(s) busy, {slowItems:N0} slow item(s), {ThreadPoolSnapshot()}.");
    }

    private static string ThreadPoolSnapshot()
    {
        ThreadPool.GetAvailableThreads(out var availableWorkers, out _);
        ThreadPool.GetMaxThreads(out var maxWorkers, out _);
        ThreadPool.GetMinThreads(out var minWorkers, out _);

#if NET6_0_OR_GREATER
        return $"thread pool {ThreadPool.ThreadCount} threads (min {minWorkers}), {maxWorkers - availableWorkers} busy, {ThreadPool.PendingWorkItemCount:N0} queued";
#else
        return $"thread pool min {minWorkers}, {maxWorkers - availableWorkers} busy";
#endif
    }
}
