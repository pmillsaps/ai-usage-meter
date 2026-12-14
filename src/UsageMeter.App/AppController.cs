using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using UsageMeter.Core;

namespace UsageMeter.App;

/// <summary>Owns the settings, the refresh schedule and the windows.</summary>
public sealed class AppController : IDisposable
{
    private readonly ConfigStore _store;
    private readonly DpapiProtector _protector = new();
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromSeconds(20) }; // then every few hours
    private readonly TrayIcon _tray;
    private readonly PopupWindow _popup;
    private WidgetWindow? _widget;
    private SettingsWindow? _settings;
    private DateTimeOffset _lastRefresh;
    private string? _announced;
    private bool _settingsOpenedWith;

    public AppController(ConfigStore store, AppConfig config)
    {
        _store = store;
        Config = config;
        Monitor = new UsageMonitor(_protector);
        Updater = new Updater(() => _settings is null && !_popup!.IsVisible);
        _tray = new TrayIcon(this);
        _popup = new PopupWindow(this);
        _refreshTimer.Tick += (_, _) => _ = RefreshAsync();
        _clockTimer.Tick += (_, _) =>
        {
            Render(); // countdowns move even when the numbers don't
            if (Config.AutoUpdate) Updater.InstallIfReady();
        };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            await Updater.CheckAsync(download: Config.AutoUpdate);
            // Asking is the default: say so once per version, and wait for a yes before downloading anything.
            if (Config.AutoUpdate || Updater.AvailableVersion is not { } version || version == _announced) return;
            _announced = version;
            _tray.NotifyUpdate(version);
            Render();
        };
    }

    public AppConfig Config { get; private set; }
    public UsageMonitor Monitor { get; }
    public Updater Updater { get; }
    public bool Refreshing { get; private set; }

    public void Start()
    {
        Apply();
        _clockTimer.Start();
        if (Updater.Installed) _updateTimer.Start();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        if (!Config.TrayIconPromoted) _ = PromoteTrayIconAsync();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Application.Current.Dispatcher.BeginInvoke(() => _ = RefreshAsync());
    }

    /// <summary>Windows lists a new icon a moment after it appears, and hides it in the overflow menu until told otherwise.</summary>
    private async Task PromoteTrayIconAsync()
    {
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(1000);
            if (!TrayIcon.TryPromote()) continue;
            Config.TrayIconPromoted = true;
            Save();
            return;
        }
    }

    private void Apply()
    {
        _refreshTimer.Interval = TimeSpan.FromMinutes(Config.RefreshMinutes);
        _refreshTimer.Stop();
        _refreshTimer.Start();
        if (Config.ShowTaskbarWidget && _widget is null)
        {
            _widget = new WidgetWindow(this);
            _widget.Show();
        }
        else if (!Config.ShowTaskbarWidget && _widget is not null)
        {
            _widget.Close();
            _widget = null;
        }
        Render();
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (Refreshing) return;
        Refreshing = true;
        _lastRefresh = DateTimeOffset.UtcNow;
        Render();
        var config = Config;
        try
        {
            await Monitor.RefreshAsync(config, _ => Application.Current?.Dispatcher.BeginInvoke(Render));
        }
        finally { Refreshing = false; }
        Render();

        // Always drain, so turning notifications on later doesn't replay old alerts.
        var alerts = Monitor.TakeAlerts(config, DateTimeOffset.UtcNow);
        if (config.Notifications && alerts.Count > 0) _tray.Notify(alerts);
        if (config != Config) _ = RefreshAsync(); // settings changed while this was running
    }

    private void Render()
    {
        _tray.Render();
        _widget?.Render();
        if (_popup.IsVisible) _popup.Render();
    }

    public PixelRect? WidgetBounds => _widget?.Bounds;

    public void TogglePopup()
    {
        if (!_popup.Toggle()) return;
        if (DateTimeOffset.UtcNow - _lastRefresh > TimeSpan.FromMinutes(1)) _ = RefreshAsync();
    }

    /// <summary>A quick change from a menu: applied and saved at once.</summary>
    public void Change(Action<AppConfig> change)
    {
        change(Config);
        Save();
        Render();
    }

    public void SignIn(ProviderConfig p) => AccountCommands.Run(p, signIn: true, done: () => _ = RefreshAsync());

    public void SignOut(ProviderConfig p)
    {
        var answer = MessageBox.Show($"Sign out of {p.Name}? Its command line tool will need a new sign-in before you can use it again.",
            "AI Usage Meter", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.OK) AccountCommands.Run(p, signIn: false, done: () => _ = RefreshAsync());
    }

    /// <summary>The same menu as the tray icon, at the mouse pointer.</summary>
    public void ShowMenu() => _tray.ShowMenu();

    public void ShowProviderMenu(ProviderConfig p) => _tray.ShowProviderMenu(p);

    public void Save()
    {
        try { _store.Save(Config); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"Settings couldn't be saved.\n\n{e.Message}", "AI Usage Meter", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>For the notification: confirms first, since a click on it may be a stray one.</summary>
    public async Task ConfirmUpdateAsync()
    {
        if (Updater.AvailableVersion is not { } version) return;
        var answer = MessageBox.Show($"Install AI Usage Meter {version} now? The meter closes and reopens in a few seconds.",
            "AI Usage Meter", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) await UpdateNowAsync();
    }

    /// <summary>"Check for updates", or "Install" once one is known: installs at once if there is one, and always says what happened.</summary>
    public async Task UpdateNowAsync()
    {
        if (await Updater.CheckAsync(download: true) is { } error)
            MessageBox.Show($"Couldn't check for updates.\n\n{error}", "AI Usage Meter", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (Updater.AvailableVersion is null)
            MessageBox.Show($"You have the latest version ({Updater.CurrentVersion}).", "AI Usage Meter");
        else Updater.InstallIfReady(force: true);
    }

    public void OpenSettings()
    {
        if (_settings is not null)
        {
            _settings.Activate();
            return;
        }
        _settingsOpenedWith = Config.AutoUpdate;
        _settings = new SettingsWindow(Config, _protector, _store.FilePath);
        _settings.Closed += (_, _) => _settings = null;
        _settings.Saved += updated =>
        {
            // These can change from outside the dialog while it is open.
            updated.WidgetOnTaskbar = Config.WidgetOnTaskbar;
            updated.WidgetAnchor = Config.WidgetAnchor;
            updated.WidgetLocked = Config.WidgetLocked;
            updated.WidgetOffset = Config.WidgetOffset;
            updated.WidgetOpacity = Config.WidgetOpacity;
            updated.StripLimits = Config.StripLimits;
            updated.WidgetVertical = Config.WidgetVertical;
            updated.AutoUpdate = Config.AutoUpdate == _settingsOpenedWith ? updated.AutoUpdate : Config.AutoUpdate;
            updated.TrayIconPromoted = Config.TrayIconPromoted;
            updated.PinnedProviderId = Config.PinnedProviderId;
            Config = updated;
            Save();
            Apply();
        };
        _settings.Show();
        _settings.Activate();
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _refreshTimer.Stop();
        _clockTimer.Stop();
        _updateTimer.Stop();
        _tray.Dispose();
    }
}
