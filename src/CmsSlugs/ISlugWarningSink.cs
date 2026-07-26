namespace CmsSlugs;

/// <summary>
/// A tiny logging seam so core stays dependency-free (no Microsoft.Extensions.Logging in core).
/// An adapter supplies an implementation that forwards to its real logger; stores given none use
/// <see cref="NullSlugWarningSink"/> and drop warnings.
/// </summary>
public interface ISlugWarningSink
{
    /// <summary>Record a warning. Implementations must be safe to call from parallel workers.</summary>
    void Warn(string message);
}

/// <summary>The default no-op sink. Use <see cref="Instance"/> rather than allocating.</summary>
public sealed class NullSlugWarningSink : ISlugWarningSink
{
    /// <summary>The shared instance.</summary>
    public static readonly NullSlugWarningSink Instance = new();

    /// <inheritdoc />
    public void Warn(string message) { }
}
