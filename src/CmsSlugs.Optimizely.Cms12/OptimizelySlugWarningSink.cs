using EPiServer.Logging;

namespace CmsSlugs.Optimizely.Cms12;

/// <summary>
/// Routes core's dependency-free warning seam into EPiServer logging. Registered by
/// <c>AddCmsSlugs()</c>; replace it by registering your own <see cref="ISlugWarningSink"/> first.
/// </summary>
public sealed class OptimizelySlugWarningSink : ISlugWarningSink
{
    private static readonly ILogger Log = LogManager.GetLogger(typeof(OptimizelySlugWarningSink));

    /// <inheritdoc />
    public void Warn(string message) => Log.Warning(message);
}
