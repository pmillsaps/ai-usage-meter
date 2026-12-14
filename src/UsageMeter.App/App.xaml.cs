using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using UsageMeter.Core;
using UsageMeter.Core.Providers;

namespace UsageMeter.App;

public partial class App : Application
{
    public const string StatusLineArgument = "--statusline";

    private Mutex? _single;
    private EventWaitHandle? _showPanel;
    private AppController? _controller;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains(StatusLineArgument))
        {
            CaptureStatusLine();
            Shutdown();
            return;
        }

        _single = new Mutex(true, @"Local\AIUsageMeter", out var first);
        _showPanel = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AIUsageMeter.Show");
        if (!first)
        {
            _showPanel.Set(); // the running copy opens its panel
            Shutdown();
            return;
        }

        var store = new ConfigStore(ConfigStore.DefaultDirectory);
        AppConfig config;
        try { config = store.Load(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"The settings file can't be read, so nothing was changed.\n\n{store.FilePath}\n\n{ex.Message}\n\nFix it, or delete it to start over.",
                "AI Usage Meter", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // A tray app with no console would otherwise vanish without a trace.
        DispatcherUnhandledException += (_, args) =>
        {
            try { File.AppendAllText(Path.Combine(store.Directory, "error.log"), $"{DateTime.Now:s} {args.Exception}\n\n"); }
            catch (IOException) { }
            args.Handled = true;
        };

        _controller = new AppController(store, config);
        _controller.Start();
        ThreadPool.RegisterWaitForSingleObject(_showPanel, (_, _) => Dispatcher.BeginInvoke(() => _controller.TogglePopup()), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _controller?.Dispose();
        _single?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Runs as Claude Code's status line command, which must never fail loudly.</summary>
    private static void CaptureStatusLine()
    {
        var line = "Claude";
        try
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            line = StatusLineCapture.Run(reader.ReadToEnd(), ClaudeCodeProvider.DefaultCachePath, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        using var output = Console.OpenStandardOutput();
        output.Write(Encoding.UTF8.GetBytes(line));
    }
}
