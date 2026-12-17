using EPiServer.Logging;
using EPiServer.PlugIn;
using EPiServer.Scheduler;
using Microsoft.Extensions.Options;

namespace CmsSlugs.Optimizely.Cms12;

/// <summary>
/// "Rebuild Slug Index" — full repopulation via <see cref="ISlugStore.Rebuild"/>.
/// Primary population path for durable stores (run once after deploy to seed); a manual refresh
/// for the in-memory store.
/// </summary>
[ScheduledPlugIn(
    DisplayName = "Rebuild Slug Index",
    Description = "Rebuilds the CmsSlugs (slug, culture) -> content index from the configured ISlugSource.",
    GUID = "7E2D1F4A-3C90-4B6E-9A1D-5F0C7B2E8A11")]
public sealed class RebuildSlugIndexJob : ScheduledJobBase
{
    private static readonly ILogger Log = LogManager.GetLogger(typeof(RebuildSlugIndexJob));

    // How often the job's status message is updated with progress.
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(5);

    private readonly ISlugIndexBuilder _builder;
    private readonly ISlugStore _store;
    private readonly ISlugSource _source;
    private readonly SlugIndexDiagnostics _diagnostics;
    private readonly SlugIndexOptions _options;
    private volatile bool _stopRequested;

    public RebuildSlugIndexJob(ISlugIndexBuilder builder, ISlugStore store, ISlugSource source, SlugIndexDiagnostics diagnostics, IOptions<SlugIndexOptions> options)
    {
        _builder = builder;
        _store = store;
        _source = source;
        _diagnostics = diagnostics;
        _options = options.Value;
        IsStoppable = true;
    }

    private void ReportProgress()
    {
        var total = _diagnostics.Total;
        OnStatusChanged(total > 0
            ? $"Read {_diagnostics.Processed:N0} of {total:N0} items ({_diagnostics.Processed * 100.0 / total:0.#}%)."
            : "Listing the items to index...");
    }

    public override void Stop()
    {
        _stopRequested = true;
        Log.Information("CmsSlugs \"Rebuild Slug Index\" job: stop requested.");
    }

    public override string Execute()
    {
        _stopRequested = false;
        Log.Information("CmsSlugs \"Rebuild Slug Index\" job started.");

        // Show progress in the scheduled job's status while the rebuild runs.
        using (new Timer(_ => ReportProgress(), null, ProgressInterval, ProgressInterval))
        {
            _builder.Rebuild(_store, _source, _diagnostics, _options, stopRequested: () => _stopRequested);
        }

        var count = _diagnostics.LastBuildEntryCount ?? _store.Count;

        Log.Information($"CmsSlugs \"Rebuild Slug Index\" job finished: {count:N0} entries, stopped early: {_stopRequested}.");

        return _stopRequested
            ? $"Stop requested. Index rebuilt with {count:N0} entries before stopping."
            : $"Index rebuilt: {count:N0} entries.";
    }

}
