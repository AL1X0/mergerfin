using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.MergerFin.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.MergerFin;

/// <summary>
/// Main MergerFin Jellyfin plugin entrypoint.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static readonly Guid PluginGuid = Guid.Parse("7f3b9c42-6a1e-4b8d-9e2a-5c1f8a3d7b01");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        EnsurePluginImage();
    }

    /// <summary>File name of the plugin image, next to the DLL (meta.json "imagePath").</summary>
    public const string ImageFileName = "thumb.png";

    /// <summary>
    /// Writes the plugin image next to the DLL when it is missing (manual installs that only copied the DLL),
    /// so Dashboard -> Plugins shows the MergerFin image instead of a blank card.
    /// </summary>
    private void EnsurePluginImage()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(AssemblyFilePath);
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }

            var target = System.IO.Path.Combine(dir, ImageFileName);
            if (System.IO.File.Exists(target))
            {
                return;
            }

            using var res = GetType().Assembly.GetManifestResourceStream(GetType().Namespace + ".Images." + ImageFileName);
            if (res == null)
            {
                return;
            }

            using var file = System.IO.File.Create(target);
            res.CopyTo(file);
        }
        catch
        {
            // Read-only plugin folder: the image is cosmetic, never block loading.
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "MergerFin";

    public override Guid Id => PluginGuid;

    public override string Description =>
        "Federates remote Jellyfin servers into your local Jellyfin libraries with multi-version deduplication, per-user upstream account mapping, and watch-state sync.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "MergerFin",
                // Listed in the dashboard menu under Plugins, with its own icon (Material icon name).
                EnableInMainMenu = true,
                MenuIcon = "call_merge",
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    GetType().Namespace)
            }
        ];
    }
}
