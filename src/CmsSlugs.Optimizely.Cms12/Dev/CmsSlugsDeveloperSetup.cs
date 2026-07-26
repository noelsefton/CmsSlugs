using Microsoft.AspNetCore.Builder;

namespace CmsSlugs.Optimizely.Cms12.Dev;

/// <summary>
/// Developer conveniences for CmsSlugs (CMS 12 / ASP.NET Core only).
/// </summary>
public static class CmsSlugsDeveloperSetupExtensions
{
    /// <summary>
    /// Injects a small live index-status indicator into every HTML response (like the Optimizely
    /// trial banner) and serves the status it polls. Intended for development only — call inside a
    /// development branch, early in the pipeline:
    /// <code>if (env.IsDevelopment()) app.DeveloperSetup(o => o.Corner = IndicatorCorner.BottomLeft);</code>
    /// </summary>
    public static IApplicationBuilder CmsSlugsDeveloperSetup(
        this IApplicationBuilder app, Action<CmsSlugsDeveloperOptions>? configure = null)
    {
        var options = new CmsSlugsDeveloperOptions();
        configure?.Invoke(options);
        return app.UseMiddleware<CmsSlugsIndicatorMiddleware>(options);
    }
}