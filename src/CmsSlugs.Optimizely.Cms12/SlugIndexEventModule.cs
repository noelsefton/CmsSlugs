using EPiServer;
using EPiServer.Core;
using EPiServer.Framework;
using EPiServer.Framework.Initialization;
using EPiServer.Logging;
using EPiServer.ServiceLocation;
using Microsoft.Extensions.Options;

namespace CmsSlugs.Optimizely.Cms12;

/// <summary>
/// Keeps the index fresh on content change and seeds the in-memory store at startup.
/// Subscribes to <see cref="IContentEvents"/> and, on each change, removes the content's existing
/// slugs then re-sets whatever the source now produces. An empty source result (e.g. unpublished)
/// leaves the content removed. The startup boot scan that the spec assigns to an IHostedService
/// lives here instead, behind <see cref="ISlugStore.RequiresBootScan"/> and
/// <see cref="SlugIndexOptions.BootScanOnStartup"/>, so a single code path covers both CMS 11
/// (no generic host) and CMS 12. The scan itself is deferred to
/// <see cref="InitializationEngine.InitComplete"/>: content providers registered by other init
/// modules (e.g. Commerce's catalog provider) may not exist yet while modules are still
/// initializing, and scanning through them any earlier fails.
/// </summary>
// No [ModuleDependency] on EPiServer.Web.InitializationModule: that type lives in different
// assemblies across CMS 11 (System.Web) and CMS 12 (AspNetCore) and is not in EPiServer.CMS.Core.
// Initializable modules run after the DI container is built, so IContentEvents/ISlugStore resolve
// fine here without it.
[InitializableModule]
public sealed class SlugIndexEventModule : IInitializableModule
{
    private static readonly ILogger Log = LogManager.GetLogger(typeof(SlugIndexEventModule));

    private IContentEvents? _events;
    private ISlugStore? _store;
    private ISlugSource? _source;
    private ISlugIndexBuilder? _builder;
    private SlugIndexDiagnostics? _diagnostics;
    private SlugIndexOptions? _options;
    private bool _bootScanQueued;

    public void Initialize(InitializationEngine context)
    {
        var services = context.Locate.Advanced;
        _events = services.GetInstance<IContentEvents>();
        _store = services.GetInstance<ISlugStore>();
        _source = services.GetInstance<ISlugSource>();
        _builder = services.GetInstance<ISlugIndexBuilder>();
        _diagnostics = services.GetInstance<SlugIndexDiagnostics>();
        _options = services.GetInstance<IOptions<SlugIndexOptions>>().Value;

        _events.PublishedContent += OnChanged;
        _events.MovedContent += OnChanged;
        _events.DeletedContent += OnDeleted;

        // The in-memory store is empty every start: populate it off the startup thread. Deferred to
        // InitComplete because other init modules (Commerce in particular) register content
        // providers the scan reads through; scanning here would race them. Initialize can re-run if
        // the engine retries after another module's failure, hence the queued flag. Skipped
        // entirely when SlugIndexOptions.BootScanOnStartup is false — the index then stays empty
        // until the "Rebuild Slug Index" job runs.
        Log.Information($"CmsSlugs event module initializing: store {_store.GetType().FullName} (requires boot scan: {_store.RequiresBootScan}), source {_source.GetType().FullName}, BootScanOnStartup {_options.BootScanOnStartup}, BootScanMaxDegreeOfParallelism {_options.BootScanMaxDegreeOfParallelism}, BootScanDelay {_options.BootScanDelay}, MaxDegreeOfParallelism {_options.MaxDegreeOfParallelism}.");

        if (_store.RequiresBootScan && _options.BootScanOnStartup && !_bootScanQueued)
        {
            _bootScanQueued = true;
            context.InitComplete += OnInitComplete;
            Log.Information("CmsSlugs boot scan queued to start when initialization completes.");
        }
        else
        {
            Log.Information($"CmsSlugs boot scan not queued (requires boot scan: {_store.RequiresBootScan}, BootScanOnStartup: {_options.BootScanOnStartup}, already queued: {_bootScanQueued}).");
        }
    }

    public void Uninitialize(InitializationEngine context)
    {
        context.InitComplete -= OnInitComplete;
        _bootScanQueued = false;

        if (_events is null) return;
        _events.PublishedContent -= OnChanged;
        _events.MovedContent -= OnChanged;
        _events.DeletedContent -= OnDeleted;
    }

    private void OnInitComplete(object? sender, EventArgs e)
    {
        Log.Information($"CmsSlugs: initialization complete on thread {Environment.CurrentManagedThreadId}; starting the boot scan in the background.");

        if (_store is not null && _source is not null && _builder is not null && _diagnostics is not null)
        {
            BootScan(_builder, _store, _source, _diagnostics, _options);
        }
        else
        {
            Log.Warning("CmsSlugs boot scan skipped: the module's services were not resolved.");
        }
    }

    private static void BootScan(ISlugIndexBuilder builder, ISlugStore store, ISlugSource source, SlugIndexDiagnostics diagnostics, SlugIndexOptions? options)
    {
        options ??= new SlugIndexOptions();
        var queuedUtc = DateTime.UtcNow;

        // The boot scan reads with its own (lower) worker count, so it leaves the database and CPU
        // to the requests the site is serving while it starts up.
        var bootOptions = new SlugIndexOptions
        {
            MaxDegreeOfParallelism = BootScanWorkerCount(options),
            BootScanOnStartup = options.BootScanOnStartup,
            BootScanMaxDegreeOfParallelism = options.BootScanMaxDegreeOfParallelism,
            BootScanDelay = options.BootScanDelay
        };

        // A dedicated thread, not Task.Run: the scan can take minutes and must not hold a
        // thread-pool thread for that long while the site is starting.
        var thread = new Thread(() =>
        {
            try
            {
                if (bootOptions.BootScanDelay > TimeSpan.Zero)
                {
                    Log.Information($"CmsSlugs boot scan waiting {bootOptions.BootScanDelay.TotalSeconds:0.###}s (BootScanDelay) before it starts.");
                    Thread.Sleep(bootOptions.BootScanDelay);
                }

                Log.Information($"CmsSlugs boot scan running on dedicated thread {Environment.CurrentManagedThreadId} with {bootOptions.MaxDegreeOfParallelism} worker(s) (BootScanMaxDegreeOfParallelism option {options.BootScanMaxDegreeOfParallelism}), {(DateTime.UtcNow - queuedUtc).TotalSeconds:0.###}s after it was queued.");

                builder.Rebuild(store, source, diagnostics, bootOptions);
                Log.Information($"CmsSlugs boot scan complete: {store.Count:N0} entries in {diagnostics.LastBuildDuration?.TotalSeconds:0.###}s.");
            }
            catch (Exception ex)
            {
                Log.Error($"CmsSlugs boot scan failed after {(DateTime.UtcNow - queuedUtc).TotalSeconds:0.###}s; resolver stays not-ready and the router falls through to its existing routing.", ex);
            }
        })
        {
            IsBackground = true,
            Name = "CmsSlugs boot scan",
            Priority = ThreadPriority.BelowNormal
        };

        // Without the initialization thread's execution context, so the scan starts with no
        // inherited ambient state (the workers suppress it too).
        using (ExecutionContext.SuppressFlow())
        {
            thread.Start();
        }
    }

    // 0 => a quarter of the logical processors, at least one.
    private static int BootScanWorkerCount(SlugIndexOptions options)
    {
        return options.BootScanMaxDegreeOfParallelism > 0
            ? options.BootScanMaxDegreeOfParallelism
            : Math.Max(1, Environment.ProcessorCount / 4);
    }

    private void OnChanged(object? sender, ContentEventArgs e)
    {
        if (_store is null || _source is null)
        {
            return;
        }

        var contentId = ContentIdCodec.Encode(e.ContentLink);

        try
        {
            // Always clear the old slugs first so a slug change / unpublish leaves no ghost entry.
            _store.RemoveByContent(contentId);

            var added = 0;
            if (e.Content is IContent content)
            {
                foreach (var entry in _source.GetForContent(content))
                {
                    _store.Set(entry);
                    added++;
                }
            }

            Log.Debug($"CmsSlugs content change {e.ContentLink} ({e.Content?.GetType().Name ?? "no content"}): slugs cleared, {added} entr{(added == 1 ? "y" : "ies")} set; index now {_store.Count:N0} entries.");
        }
        catch (Exception ex)
        {
            Log.Error($"CmsSlugs failed to update the index for {e.ContentLink}.", ex);
            throw;
        }
    }

    private void OnDeleted(object? sender, ContentEventArgs e)
    {
        if (_store is null)
        {
            return;
        }

        _store.RemoveByContent(ContentIdCodec.Encode(e.ContentLink));
        Log.Debug($"CmsSlugs content deleted {e.ContentLink}: slugs removed; index now {_store.Count:N0} entries.");
    }
}
