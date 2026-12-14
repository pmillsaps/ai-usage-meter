using System.Reflection;
using System.Windows;
using Velopack;
using Velopack.Sources;

namespace UsageMeter.App;

/// <summary>
/// Updates the installed version from the installer repository's GitHub releases.
/// Copies that were built or unzipped by hand don't update themselves.
/// </summary>
public sealed class Updater(Func<bool> canRestartNow)
{
    public const string Repository = "https://github.com/pmillsaps/ai-usage-meter-installer";

    private readonly UpdateManager _manager = new(new GithubSource(Repository, accessToken: null, prerelease: false));
    private UpdateInfo? _found;
    private bool _downloaded, _busy;

    public bool Installed => _manager.IsInstalled;

    public string CurrentVersion =>
        _manager.CurrentVersion?.ToString() ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";

    /// <summary>The newer version found at the last check, if any.</summary>
    public string? AvailableVersion => _found?.TargetFullRelease.Version.ToString();

    /// <summary>Looks for a newer version, and downloads it if asked to.</summary>
    /// <returns>Null on success, otherwise what went wrong.</returns>
    public async Task<string?> CheckAsync(bool download)
    {
        if (!Installed || _busy || _downloaded) return null;
        _busy = true;
        try
        {
            _found = await _manager.CheckForUpdatesAsync();
            if (_found is null || !download) return null;
            await _manager.DownloadUpdatesAsync(_found); // verified against the release's checksum
            _downloaded = true;
            return null;
        }
        catch (Exception e)
        {
            // Being offline or rate limited is routine; the next check tries again.
            return e.Message;
        }
        finally { _busy = false; }
    }

    /// <summary>Restarts into a downloaded update, unless a window is open (or <paramref name="force"/> is set).</summary>
    public void InstallIfReady(bool force = false)
    {
        if (!_downloaded || _found is null || !(force || canRestartNow())) return;
        _downloaded = false;
        _manager.WaitExitThenApplyUpdates(_found.TargetFullRelease, silent: true, restart: true);
        Application.Current.Shutdown();
    }
}
