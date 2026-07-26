namespace CmsSlugs.Optimizely.Cms12.Dev;

/// <summary>Options for <see cref="CmsSlugsDeveloperSetupExtensions.CmsSlugsDeveloperSetup"/>.</summary>
public sealed class CmsSlugsDeveloperOptions
{
    /// <summary>Corner the indicator sits in. Default bottom-right.</summary>
    public IndicatorCorner Corner { get; set; } = IndicatorCorner.BottomRight;

    /// <summary>Path the injected script polls, and the middleware answers, for live status.</summary>
    public string StatusPath { get; set; } = "/__cmsslugs/status";
}