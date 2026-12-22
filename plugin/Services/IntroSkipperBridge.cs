using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.MergerFin.Configuration;
using MediaBrowser.Common.Plugins;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MergerFin.Services;

/// <summary>
/// Keeps the Intro Skipper plugin away from MergerFin's own .strm folder. It hands the .strm (a text file) to
/// ffmpeg, which can only fail, and starts again on every scheduled run. Its "PathExclusions" setting (12.0+) is
/// exactly for this: only that one folder is added, local files of the same libraries are still analysed.
/// </summary>
public class IntroSkipperBridge
{
    private static readonly Guid IntroSkipperId = Guid.Parse("c83d86bb-a1e0-4c35-a113-e2101cf4ee6b");

    private readonly IPluginManager _pluginManager;
    private readonly ILogger<IntroSkipperBridge> _logger;

    public IntroSkipperBridge(IPluginManager pluginManager, ILogger<IntroSkipperBridge> logger)
    {
        _pluginManager = pluginManager;
        _logger = logger;
    }

    public void Apply(PluginConfiguration cfg)
    {
        if (!cfg.ExcludeFromIntroSkipper)
        {
            // Switched off: the entry, if any, is left to the user (they may have put it there themselves).
            return;
        }

        try
        {
            var plugin = _pluginManager.GetPlugin(IntroSkipperId)?.Instance;
            var config = plugin?.GetType().GetProperty("Configuration")?.GetValue(plugin);
            if (plugin == null || config == null ||
                config.GetType().GetProperty("PathExclusions")?.GetValue(config) is not ICollection<string> exclusions)
            {
                return;
            }

            if (!AddExclusion(exclusions, cfg.StrmOutputPath))
            {
                return;
            }

            plugin.GetType().GetMethod("SaveConfiguration", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)?.Invoke(plugin, null);
            _logger.LogInformation("MergerFin added {Path} to Intro Skipper's excluded paths", cfg.StrmOutputPath.Trim());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MergerFin could not update Intro Skipper's excluded paths");
        }
    }

    /// <summary>Adds the folder; true when the list changed.</summary>
    internal static bool AddExclusion(ICollection<string> exclusions, string? strmRoot)
    {
        var root = Normalize(strmRoot);
        if (root.Length == 0 || exclusions.Any(e => string.Equals(Normalize(e), root, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        exclusions.Add(root);
        return true;
    }

    private static string Normalize(string? path) => (path ?? string.Empty).Trim().TrimEnd('/', '\\');
}
