using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using UsageMeter.Core;
using Forms = System.Windows.Forms;

namespace UsageMeter.App;

/// <summary>The details panel: one card per provider.</summary>
public sealed class PopupWindow : Window
{
    private readonly AppController _app;
    private readonly StackPanel _cards = new();
    private readonly Button _refresh;
    private readonly ScrollViewer _scroll;
    private readonly Border _update;
    private readonly TextBlock _updateText;
    private DateTime _hiddenAt;

    public PopupWindow(AppController app)
    {
        _app = app;
        Title = "AI Usage Meter";
        Width = 340;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        FontFamily = new FontFamily("Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        _refresh = FlatButton("Refresh", () => _ = _app.RefreshAsync());
        var settings = FlatButton("Settings", () => { Hide(); _app.OpenSettings(); });
        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _cards, Focusable = false };
        var footer = new Grid { Margin = new(0, 10, 0, 0), ColumnDefinitions = { new(), new() { Width = new(8) }, new() } };
        Grid.SetColumn(settings, 2);
        footer.Children.Add(_refresh);
        footer.Children.Add(settings);
        DockPanel.SetDock(footer, Dock.Bottom);
        var install = FlatButton("Install", () => { Hide(); _ = _app.UpdateNowAsync(); });
        install.Padding = new(10, 3, 10, 3);
        DockPanel.SetDock(install, Dock.Right);
        _updateText = Text("", 11.5, Palette.Text);
        _updateText.VerticalAlignment = VerticalAlignment.Center;
        _update = new Border
        {
            Background = Palette.Card, CornerRadius = new(8), Padding = new(12, 7, 8, 7), Margin = new(0, 10, 0, 0),
            Child = new DockPanel { Children = { install, _updateText } },
        };
        DockPanel.SetDock(_update, Dock.Bottom);

        Content = new Border
        {
            Background = (Brush)Application.Current.Resources["PanelBrush"],
            BorderBrush = Palette.Line, BorderThickness = new(1), CornerRadius = new(10), Padding = new(12),
            Child = new DockPanel { Children = { footer, _update, _scroll } },
        };
        Deactivated += (_, _) => Hide();
        IsVisibleChanged += (_, _) => { if (!IsVisible) _hiddenAt = DateTime.UtcNow; };
        SizeChanged += (_, _) => Place();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Hide(); };
    }

    /// <returns>True if the panel is now open.</returns>
    public bool Toggle()
    {
        // The click that should close the panel has already closed it by taking focus away.
        if (IsVisible || DateTime.UtcNow - _hiddenAt < TimeSpan.FromMilliseconds(250))
        {
            Hide();
            return false;
        }
        _scroll.MaxHeight = SystemParameters.WorkArea.Height - 90;
        Render();
        Show();
        Place();
        Activate();
        return true;
    }

    /// <summary>Next to the strip, never over it. Without a strip, in the corner above the tray.</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || !Native.GetWindowRect(hwnd, out var rect)) return;
        var self = rect.ToPixels();
        int x, y;
        if (_app.WidgetBounds is { Width: > 0 } strip)
        {
            var area = Forms.Screen.FromPoint(new(strip.CenterX, strip.CenterY)).WorkingArea.ToPixels();
            (x, y) = WidgetAnchor.Beside(strip, self.Width, self.Height, area);
        }
        else
        {
            if (Forms.Screen.PrimaryScreen is not { } screen) return;
            (x, y) = new WidgetAnchor().Position(self.Width, self.Height, screen.WorkingArea.ToPixels());
        }
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }
    public void Render()
    {
        var now = DateTimeOffset.UtcNow;
        _refresh.Content = _app.Refreshing ? "Refreshing…" : "Refresh";
        _refresh.IsEnabled = !_app.Refreshing;
        var version = _app.Updater.AvailableVersion;
        _update.Visibility = version is null ? Visibility.Collapsed : Visibility.Visible;
        _updateText.Text = $"Version {version} is available.";
        _cards.Children.Clear();
        foreach (var p in _app.Config.Active) _cards.Children.Add(Card(p, _app.Monitor.Latest(p.Id), now));
        if (_cards.Children.Count == 0) _cards.Children.Add(Text("No providers yet. Add one in Settings.", 12, Palette.Muted));
        else ((Border)_cards.Children[^1]).Margin = new(0);
    }

    private Border Card(ProviderConfig p, UsageSnapshot? s, DateTimeOffset now)
    {
        var body = new StackPanel();

        var menu = new Button
        {
            Content = "⋯", Style = (Style)Application.Current.Resources["FlatButton"], Background = Brushes.Transparent,
            Padding = new(6, 0, 6, 2), ToolTip = "More", VerticalAlignment = VerticalAlignment.Center,
        };
        System.Windows.Automation.AutomationProperties.SetName(menu, $"More for {p.Name}");
        menu.Click += (_, _) => _app.ShowProviderMenu(p);
        var title = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                new Ellipse { Width = 9, Height = 9, Fill = Palette.Brand(p), Margin = new(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center },
                Text(p.Name, 14, Palette.Text, FontWeights.SemiBold),
            },
        };
        var plan = Text(s?.Plan?.ToUpperInvariant() ?? "", 10, Palette.Brand(p), FontWeights.SemiBold);
        plan.VerticalAlignment = VerticalAlignment.Center;
        body.Children.Add(Row(title, new StackPanel { Orientation = Orientation.Horizontal, Children = { plan, menu } }));
        if (s?.Account is { } account) body.Children.Add(Text(account, 11, Palette.Muted));

        if (s is null) body.Children.Add(Spaced(Text("Loading…", 12, Palette.Muted)));
        else
        {
            foreach (var m in s.Metrics) body.Children.Add(MetricRow(p, m, now));
            if (s.Note is { } note)
                body.Children.Add(Spaced(Text(note, 11.5, s.Status == ProviderStatus.Error ? Palette.Critical : Palette.Muted)));
            var source = string.Join(" · ", new[] { s.Source, s.AsOf is { } at ? Format.Ago(at, now) : "" }.Where(x => x.Length > 0));
            if (source.Length > 0) body.Children.Add(Spaced(Text(source, 10.5, Palette.Muted)));
        }
        return new Border { Background = Palette.Card, CornerRadius = new(8), Padding = new(12, 9, 12, 11), Margin = new(0, 0, 0, 8), Child = body };
    }

    private StackPanel MetricRow(ProviderConfig p, Metric m, DateTimeOffset now)
    {
        var known = m.Percent is not null && !(m.ResetsAt <= now);
        if (!m.IsLimit)
            return Spaced(Row(Text(m.Label, 12, Palette.Muted), Text(m.Value ?? "—", 12, Palette.Text)), 6);

        var left = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        left.Inlines.Add(new System.Windows.Documents.Run(m.Label) { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Palette.Text });
        if (m.ResetsAt is { } reset)
            left.Inlines.Add(new System.Windows.Documents.Run("   " + Format.Reset(reset, now)) { FontSize = 11, Foreground = Palette.Muted });

        var percent = known ? m.Percent!.Value : 0;
        var panel = Spaced(Row(left, Text(known ? $"{percent:0}%" : "—", known ? 15 : 12,
            known ? Palette.ForLevel(_app.Config, percent, Palette.Text) : Palette.Muted, FontWeights.SemiBold)), 9);

        var filled = Math.Clamp(percent, 0, 100);
        var bar = new Grid
        {
            Height = 5, Margin = new(0, 4, 0, 0),
            ColumnDefinitions = { new() { Width = new(filled, GridUnitType.Star) }, new() { Width = new(100 - filled, GridUnitType.Star) } },
        };
        var track = new Border { Background = Palette.Line, CornerRadius = new(2.5) };
        Grid.SetColumnSpan(track, 2);
        bar.Children.Add(track);
        if (filled > 0) bar.Children.Add(new Border { Background = Palette.ForLevel(_app.Config, percent, Palette.Brand(p)), CornerRadius = new(2.5), MinWidth = 5 });
        panel.Children.Add(bar);
        if (known && m.Value is { } value)
        {
            var detail = Text(value, 11, Palette.Muted);
            detail.Margin = new(0, 3, 0, 0);
            panel.Children.Add(detail);
        }
        return panel;
    }

    private static StackPanel Spaced(UIElement child, double top = 8) => new() { Margin = new(0, top, 0, 0), Children = { child } };

    private static DockPanel Row(UIElement left, UIElement right)
    {
        DockPanel.SetDock(right, Dock.Right);
        return new DockPanel { Children = { right, left } };
    }

    private static TextBlock Text(string text, double size, Brush color, FontWeight? weight = null) => new()
    {
        Text = text, FontSize = size, Foreground = color, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap,
    };

    private static Button FlatButton(string text, Action click)
    {
        var b = new Button { Content = text, Style = (Style)Application.Current.Resources["FlatButton"] };
        b.Click += (_, _) => click();
        return b;
    }
}
