using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MergerFin.Models;
using MediaBrowser.Common;
using MediaBrowser.Common.Updates;
using MediaBrowser.Model.Updates;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MergerFin.Services;

/// <summary>
/// Checks the MergerFin plugin manifest on GitHub for a newer compatible version and installs it through
/// Jellyfin's own installer (same path as Dashboard -> Plugins: targetAbi and MD5 checksum are verified).
/// A Jellyfin restart is then needed to load the new version.
/// </summary>
public class UpdateService
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    private readonly IInstallationManager _installer;
    private readonly IApplicationHost _appHost;
    private readonly ILogger<UpdateService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private InstallationInfo? _latest;
    private UpdateInfoResponse? _cached;
    private bool _installed;

    public UpdateService(IInstallationManager installer, IApplicationHost appHost, ILogger<UpdateService> logger)
    {
        _installer = installer;
        _appHost = appHost;
        _logger = logger;
    }

    public static Version CurrentVersion => Plugin.Instance?.Version ?? typeof(Plugin).Assembly.GetName().Version ?? new Version(0, 0);

    public async Task<UpdateInfoResponse> CheckAsync(bool force, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && _cached?.CheckedUtc != null && DateTime.UtcNow - _cached.CheckedUtc.Value < CacheFor)
            {
                return _cached;
            }

            var result = new UpdateInfoResponse
            {
                Current = CurrentVersion.ToString(),
                CheckedUtc = DateTime.UtcNow,
                Installed = _installed,
                RestartRequired = _installed || _appHost.HasPendingRestart
            };

            var url = Plugin.Instance?.Configuration.UpdateManifestUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                result.Error = "No update manifest configured.";
                return _cached = result;
            }

            try
            {
                var packages = await _installer.GetPackages("MergerFin", url.Trim(), true, ct).ConfigureAwait(false);
                var newest = _installer
                    .GetCompatibleVersions(packages, "MergerFin", Plugin.PluginGuid, null, null)
                    .Where(v => v.Version > CurrentVersion)
                    .OrderByDescending(v => v.Version)
                    .FirstOrDefault();

                _latest = newest;
                result.Latest = newest?.Version.ToString() ?? CurrentVersion.ToString();
                result.UpdateAvailable = newest != null && !_installed;
                result.Changelog = newest?.Changelog ?? string.Empty;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "MergerFin update check failed ({Url})", url);
                result.Error = ex.Message;
            }

            return _cached = result;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<UpdateInfoResponse> InstallAsync(CancellationToken ct)
    {
        var info = await CheckAsync(force: true, ct).ConfigureAwait(false);
        if (!info.UpdateAvailable || _latest == null)
        {
            return info;
        }

        if (!Uri.TryCreate(_latest.SourceUrl, UriKind.Absolute, out var source) || source.Scheme != Uri.UriSchemeHttps)
        {
            info.Error = "Refusing to install from a non-HTTPS source.";
            return info;
        }

        try
        {
            _logger.LogInformation("MergerFin installing update {Version} from {Url}", _latest.Version, _latest.SourceUrl);
            await _installer.InstallPackage(_latest, ct).ConfigureAwait(false);
            _installed = true;
            _appHost.NotifyPendingRestart();
            info.Installed = true;
            info.UpdateAvailable = false;
            info.RestartRequired = true;
            _cached = info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "MergerFin update install failed");
            info.Error = ex.Message;
        }

        return info;
    }
}
