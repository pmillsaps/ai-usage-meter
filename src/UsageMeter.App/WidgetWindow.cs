using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using UsageMeter.Core;
using Forms = System.Windows.Forms;

namespace UsageMeter.App;

/// <summary>
/// The always-visible strip. It floats above the tray unless dragged elsewhere, and keeps its distance from the nearest
/// corner. Dropped on the taskbar, it follows the taskbar instead: Windows 11 has no supported way to embed there.
/// </summary>
public sealed class WidgetWindow : Window
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);
    private readonly AppController _app;
    private readonly StackPanel _items = new() { Orientation = Orientation.Horizontal };
    private readonly DispatcherTimer _follow = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _rotate = new() { Interval = TimeSpan.FromSeconds(5) };
    private int _turn;
    private readonly Native.WinEventProc _onForeground; // held so the native hook's callback isn't collected
    private nint _hwnd, _hook;
    private System.Drawing.Point? _pressed;
    private PixelRect _boundsAtPress;
    private bool _dragged;

    public WidgetWindow(AppController app)
    {
        _app = app;
        Title = "AI Usage Meter widget";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Left = Top = -10_000; // off screen until placed
        FontFamily = new FontFamily("Segoe UI");
        Cursor = Cursors.Hand;
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x22, 0x2B)),
            BorderBrush = Palette.Line, BorderThickness = new(1), CornerRadius = new(7),
            Padding = new(4, 3, 4, 3), Child = _items,
        };

        _onForeground = (_, _, _, _, _, _, _) => Place(); // clicking the taskbar raises it above us
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE,
                Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE) | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            _hook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, 0, _onForeground, 0, 0, 0);
        };
        SizeChanged += (_, _) => Place();
        _follow.Tick += (_, _) => Place();
        _rotate.Tick += (_, _) =>
        {
            _turn++;
            Render();
        };
        Loaded += (_, _) => { Place(); _follow.Start(); };
        Closed += (_, _) =>
        {
            _follow.Stop();
            _rotate.Stop();
            Native.UnhookWinEvent(_hook);
        };
    }

    /// <summary>Where the strip is, in screen pixels.</summary>
    public PixelRect Bounds => Native.GetWindowRect(_hwnd, out var r) ? r.ToPixels() : default;

    private void Place()
    {
        if (_hwnd == 0 || _dragged) return;
        var covered = Native.IsCoveredByFullScreen(_hwnd);
        if (covered != (Visibility == Visibility.Hidden)) Visibility = covered ? Visibility.Hidden : Visibility.Visible;
        if (covered) return;

        var self = Bounds;
        var config = _app.Config;
        if (config.WidgetOnTaskbar)
        {
            if (Taskbar() is not { } bar) return; // Explorer is restarting
            var left = Math.Max(bar.Area.Left, bar.TrayLeft - config.WidgetOffset - self.Width);
            MoveTo(left, bar.Area.CenterY - self.Height / 2);
        }
        else
        {
            var screen = Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == config.WidgetAnchor.Screen) ?? Forms.Screen.PrimaryScreen;
            if (screen is null) return;
            var (x, y) = config.WidgetAnchor.Position(self.Width, self.Height, screen.WorkingArea.ToPixels());
            MoveTo(x, y);
        }
    }

    private void MoveTo(int x, int y) =>
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

    private static (PixelRect Area, int TrayLeft)? Taskbar()
    {
        var taskbar = Native.FindWindowEx(0, 0, "Shell_TrayWnd", null);
        if (taskbar == 0 || !Native.GetWindowRect(taskbar, out var bar)) return null;
        var tray = Native.FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        return (bar.ToPixels(), tray != 0 && Native.GetWindowRect(tray, out var area) ? area.Left : bar.Right);
    }

    /// <summary>Anchors the strip where it was dropped: on the taskbar if it landed there, otherwise to the nearest corner.</summary>
    private void AnchorHere()
    {
        var self = Bounds;
        var config = _app.Config;
        config.WidgetOnTaskbar = Taskbar() is { } bar && self.CenterY >= bar.Area.Top && self.CenterY < bar.Area.Bottom
                                 && self.CenterX >= bar.Area.Left && self.CenterX < bar.Area.Right;
        if (config.WidgetOnTaskbar) config.WidgetOffset = Math.Max(0, Taskbar()!.Value.TrayLeft - self.Right);
        else
        {
            var screen = Forms.Screen.FromPoint(new(self.CenterX, self.CenterY));
            config.WidgetAnchor = WidgetAnchor.FromDrop(self, screen.WorkingArea.ToPixels(), screen.DeviceName);
        }
        _dragged = false;
        Place();
        _app.Save();
    }
    public void Render()
    {
        var now = DateTimeOffset.UtcNow;
        var config = _app.Config;
        Opacity = config.WidgetOpacity / 100.0;
        Place();
        var shown = config.WidgetShowsAll ? config.Active : new[] { _app.Monitor.Headline(config, now) }.OfType<ProviderConfig>();
        _items.Orientation = config.WidgetVertical ? Orientation.Vertical : Orientation.Horizontal;
        _items.Children.Clear();
        var anyRotating = false;
        foreach (var p in shown)
        {
            var snapshot = _app.Monitor.Latest(p.Id);
            var metrics = snapshot?.ForStrip(config.StripLimits, _turn, now) ?? [];
            anyRotating |= config.StripLimits == StripLimits.Rotate && snapshot?.ForStrip(StripLimits.All, 0, now).Count > 1;
            _items.Children.Add(Item(p, snapshot, metrics, now));
        }
        if (_items.Children.Count == 0)
            _items.Children.Add(new TextBlock { Text = "No providers", Foreground = Palette.Muted, FontSize = 11, Margin = new(6, 4, 6, 4) });
        if (anyRotating != _rotate.IsEnabled) _rotate.IsEnabled = anyRotating;
    }

    private StackPanel Item(ProviderConfig p, UsageSnapshot? snapshot, IReadOnlyList<Metric> metrics, DateTimeOffset now)
    {
        var stale = snapshot?.AsOf is { } at && now - at > StaleAfter;
        var badge = new Border
        {
            Background = Palette.Brand(p), CornerRadius = new(4), Padding = new(4, 1, 4, 2), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = p.Badge.Length > 0 ? p.Badge : p.Name[..Math.Min(3, p.Name.Length)].ToUpperInvariant(),
                FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Brushes.Black,
            },
        };
        var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = _app.Config.WidgetVertical ? new(4, 2, 4, 2) : new(4, 0, 4, 0), Background = Brushes.Transparent, Children = { badge } };

        if (metrics.Count == 0)
        {
            var status = snapshot switch
            {
                null => "loading",
                { Status: ProviderStatus.Error } => "error",
                { Status: ProviderStatus.Waiting } => "waiting",
                _ => "no limit",
            };
            item.Children.Add(Column("–", null, status, stale));
            return item;
        }
        foreach (var m in metrics)
        {
            var when = stale ? Age(now - snapshot!.AsOf!.Value) + " old" : m.ResetsAt is { } r ? Format.Span(r - now) : "";
            item.Children.Add(Column($"{m.Percent:0}%", m.Percent, when.Length > 0 ? $"{Format.Short(m.Label)} · {when}" : Format.Short(m.Label), stale));
        }
        return item;
    }

    private static string Age(TimeSpan t) => t.TotalHours < 24 ? $"{(int)t.TotalHours}h" : $"{(int)t.TotalDays}d";

    private StackPanel Column(string value, double? percent, string detail, bool stale) => new()
    {
        Margin = new(7, 0, 0, 0), MinWidth = 34, Opacity = stale ? 0.7 : 1,
        Children =
        {
            new TextBlock
            {
                Text = value, FontSize = 13, FontWeight = FontWeights.SemiBold, LineHeight = 15, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = percent is { } v ? Palette.ForLevel(_app.Config, v, Palette.Text) : Palette.Muted,
            },
            new TextBlock
            {
                Text = detail, FontSize = 9.5, LineHeight = 12, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = Palette.Muted,
            },
        },
    };
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _pressed = Forms.Cursor.Position;
        _boundsAtPress = Bounds;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_pressed is not { } start || _app.Config.WidgetLocked) return;
        var pointer = Forms.Cursor.Position;
        int dx = pointer.X - start.X, dy = pointer.Y - start.Y;
        if (!_dragged && Math.Abs(dx) + Math.Abs(dy) < 6) return;
        _dragged = true;
        MoveTo(_boundsAtPress.Left + dx, _boundsAtPress.Top + dy);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_pressed is null) return;
        var dragged = _dragged;
        ReleaseMouseCapture(); // drops it, if it was being dragged
        if (!dragged) _app.TogglePopup();
    }

    /// <summary>Also runs when something else takes the mouse mid-drag, so the strip can't get stuck.</summary>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _pressed = null;
        if (_dragged) AnchorHere();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) => _app.ShowMenu();
}
