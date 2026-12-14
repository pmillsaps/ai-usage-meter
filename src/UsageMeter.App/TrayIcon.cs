using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using Microsoft.Win32;
using UsageMeter.Core;
using Forms = System.Windows.Forms;

namespace UsageMeter.App;

/// <summary>The notification area icon: a small badge with the headline percentage.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly AppController _app;
    private readonly Forms.NotifyIcon _icon = new();
    private (string Text, Color Color) _drawn;
    private Forms.ContextMenuStrip? _pointerMenu;
    private bool _balloonIsUpdate;

    public TrayIcon(AppController app)
    {
        _app = app;
        Draw("–", Color.Gray);
        _icon.Text = "AI Usage Meter";
        _icon.ContextMenuStrip = new Forms.ContextMenuStrip();
        _icon.ContextMenuStrip.Opening += (_, e) =>
        {
            BuildMenu(_icon.ContextMenuStrip.Items);
            e.Cancel = false; // WinForms cancels when the menu starts out empty
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) _app.TogglePopup();
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_balloonIsUpdate) _ = _app.ConfirmUpdateAsync();
            else _app.TogglePopup();
        };
        _icon.Visible = true;
    }

    private void BuildMenu(Forms.ToolStripItemCollection items)
    {
        items.Clear();
        items.Add("Open", null, (_, _) => _app.TogglePopup());
        items.Add("Refresh now", null, (_, _) => _ = _app.RefreshAsync());
        var lead = new Forms.ToolStripMenuItem("Show on icon");
        Choice("Closest to its limit", null);
        foreach (var p in _app.Config.Active) Choice(p.Name, p.Id);
        items.Add(lead);

        var account = new Forms.ToolStripMenuItem("Account");
        foreach (var p in _app.Config.Active.Where(AccountCommands.Supports))
        {
            var one = new Forms.ToolStripMenuItem(Escape(p.Name));
            AddAccountItems(one.DropDownItems, p);
            account.DropDownItems.Add(one);
        }
        if (account.HasDropDownItems) items.Add(account);
        items.Add(new Forms.ToolStripSeparator());

        if (_app.Config.ShowTaskbarWidget)
        {
            var limits = new Forms.ToolStripMenuItem("Limits shown");
            foreach (var (mode, text) in new[] { (StripLimits.All, "All of them"), (StripLimits.Rotate, "Take turns"), (StripLimits.Highest, "Only the highest") })
                limits.DropDownItems.Add(new Forms.ToolStripMenuItem(text, null, (_, _) => _app.Change(c => c.StripLimits = mode))
                    { Checked = _app.Config.StripLimits == mode });
            items.Add(limits);
            var layout = new Forms.ToolStripMenuItem("Layout");
            foreach (var (vertical, text) in new[] { (false, "Horizontal"), (true, "Vertical") })
                layout.DropDownItems.Add(new Forms.ToolStripMenuItem(text, null, (_, _) => _app.Change(c => c.WidgetVertical = vertical))
                    { Checked = _app.Config.WidgetVertical == vertical });
            items.Add(layout);
            var opacity = new Forms.ToolStripMenuItem("Opacity");
            foreach (var value in new[] { 100, 95, 85, 70, 55, 40 })
                opacity.DropDownItems.Add(new Forms.ToolStripMenuItem($"{value}%", null, (_, _) => _app.Change(c => c.WidgetOpacity = value))
                    { Checked = _app.Config.WidgetOpacity == value });
            items.Add(opacity);

            var position = new Forms.ToolStripMenuItem("Position");
            position.DropDownItems.Add(new Forms.ToolStripMenuItem("Above the tray", null, (_, _) => _app.Change(c =>
            {
                c.WidgetOnTaskbar = false;
                c.WidgetAnchor = new();
            })) { Checked = !_app.Config.WidgetOnTaskbar && _app.Config.WidgetAnchor == new WidgetAnchor() });
            position.DropDownItems.Add(new Forms.ToolStripMenuItem("On the taskbar", null, (_, _) => _app.Change(c =>
            {
                c.WidgetOnTaskbar = true;
                c.WidgetOffset = AppConfig.DefaultWidgetOffset;
            })) { Checked = _app.Config.WidgetOnTaskbar });
            position.DropDownItems.Add(new Forms.ToolStripSeparator());
            position.DropDownItems.Add(new Forms.ToolStripMenuItem("Lock in place", null, (_, _) => _app.Change(c => c.WidgetLocked = !c.WidgetLocked))
                { Checked = _app.Config.WidgetLocked });
            items.Add(position);
        }
        var autostart = Autostart.Enabled;
        items.Add(new Forms.ToolStripMenuItem("Start with Windows", null, (_, _) => Autostart.Enabled = !autostart) { Checked = autostart });
        items.Add("Settings…", null, (_, _) => _app.OpenSettings());
        if (_app.Updater.Installed)
        {
            var updates = new Forms.ToolStripMenuItem("Updates");
            updates.DropDownItems.Add(_app.Updater.AvailableVersion is { } v ? $"Install update {v}" : "Check for updates", null, (_, _) => _ = _app.UpdateNowAsync());
            updates.DropDownItems.Add(new Forms.ToolStripMenuItem("Install without asking", null, (_, _) => _app.Change(c => c.AutoUpdate = !c.AutoUpdate))
                { Checked = _app.Config.AutoUpdate });
            items.Add(updates);
        }
        items.Add(new Forms.ToolStripSeparator());
        items.Add(new Forms.ToolStripMenuItem($"Version {_app.Updater.CurrentVersion}") { Enabled = false });
        items.Add("Exit", null, (_, _) => System.Windows.Application.Current.Shutdown());

        void Choice(string text, string? id) => lead.DropDownItems.Add(
            new Forms.ToolStripMenuItem(Escape(text), null, (_, _) => Pin(id)) { Checked = _app.Config.PinnedProviderId == id });
    }

    public void ShowMenu() => ShowAtPointer(BuildMenu);

    public void ShowProviderMenu(ProviderConfig p) => ShowAtPointer(items =>
    {
        var pinned = _app.Config.PinnedProviderId == p.Id;
        items.Add(new Forms.ToolStripMenuItem("Always show on the tray icon", null, (_, _) => Pin(pinned ? null : p.Id)) { Checked = pinned });
        if (AccountCommands.Supports(p)) AddAccountItems(items, p);
    });

    private void AddAccountItems(Forms.ToolStripItemCollection items, ProviderConfig p)
    {
        items.Add("Login…", null, (_, _) => _app.SignIn(p));
        items.Add("Logout…", null, (_, _) => _app.SignOut(p));
    }

    private void Pin(string? id) => _app.Change(c => c.PinnedProviderId = id);

    /// <summary>A single &amp; would underline the next letter.</summary>
    private static string Escape(string text) => text.Replace("&", "&&");

    private void ShowAtPointer(Action<Forms.ToolStripItemCollection> build)
    {
        _pointerMenu?.Dispose();
        _pointerMenu = new Forms.ContextMenuStrip();
        build(_pointerMenu.Items);
        _pointerMenu.Show(Forms.Cursor.Position);
    }

    public void Render()
    {
        var now = DateTimeOffset.UtcNow;
        var provider = _app.Monitor.Headline(_app.Config, now);
        var metric = provider is null ? null : _app.Monitor.Latest(provider.Id)?.Headline(now);
        if (metric?.Percent is { } pct)
        {
            var brand = Palette.Parse(provider!.Color);
            var color = pct >= _app.Config.CriticalPercent ? Color.FromArgb(0xC9, 0x3A, 0x3A)
                : pct >= _app.Config.WarnPercent ? Color.FromArgb(0xB8, 0x7A, 0x10)
                : Color.FromArgb(brand.R * 2 / 3, brand.G * 2 / 3, brand.B * 2 / 3); // darkened so white digits stay readable
            Draw(pct >= 99.5 ? "!!" : $"{pct:0}", color);
        }
        else Draw("–", Color.Gray);

        var lines = _app.Config.Active.Select(p =>
            $"{p.Name}: {(_app.Monitor.Latest(p.Id)?.Headline(now) is { } m ? $"{m.Percent:0}% of {m.Label}" : "no data")}");
        var text = string.Join("\n", lines);
        _icon.Text = text.Length == 0 ? "AI Usage Meter" : text.Length > 127 ? text[..126] + "…" : text; // Windows caps tooltips at 127
    }

    public void NotifyUpdate(string version)
    {
        _balloonIsUpdate = true;
        _icon.ShowBalloonTip(15_000, $"AI Usage Meter {version} is available",
            "Click here to install it, or use Install in the meter's panel.", Forms.ToolTipIcon.Info);
    }

    public void Notify(List<Alert> alerts)
    {
        _balloonIsUpdate = false;
        var now = DateTimeOffset.UtcNow;
        var body = string.Join("\n", alerts.Select(a =>
            $"{a.Provider.Name}: {a.Metric.Percent:0}% of {a.Metric.Label} used" + (a.Metric.ResetsAt is { } r ? $", {Format.Reset(r, now)}" : "")));
        var critical = alerts.Any(a => a.Critical);
        _icon.ShowBalloonTip(10_000, critical ? "Almost out of usage" : "Usage is getting high",
            body, critical ? Forms.ToolTipIcon.Error : Forms.ToolTipIcon.Warning);
    }

    private void Draw(string text, Color color)
    {
        if (_drawn == (text, color)) return;
        _drawn = (text, color);
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        using (var path = new GraphicsPath())
        using (var fill = new SolidBrush(color))
        using (var font = new Font("Segoe UI", 21, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            path.AddArc(0, 0, 12, 12, 180, 90);
            path.AddArc(19, 0, 12, 12, 270, 90);
            path.AddArc(19, 19, 12, 12, 0, 90);
            path.AddArc(0, 19, 12, 12, 90, 90);
            path.CloseFigure();
            g.FillPath(fill, path);
            g.DrawString(text, font, Brushes.White, new RectangleF(0, 0, 32, 32), format);
        }
        var handle = bmp.GetHicon();
        using (var temp = Icon.FromHandle(handle))
        {
            var old = _icon.Icon;
            _icon.Icon = (Icon)temp.Clone();
            old?.Dispose();
        }
        Native.DestroyIcon(handle);
    }

    /// <summary>
    /// Windows 11 puts new icons in the overflow menu. This is the same switch as Settings > Personalization >
    /// Taskbar > Other system tray icons. Returns false until Windows has listed the icon.
    /// </summary>
    public static bool TryPromote()
    {
        using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
        if (root is null || Environment.ProcessPath is not { } exe) return false;
        // Windows may store the folder as a {GUID}, so compare from the last folder on.
        var tail = Path.Combine(Path.GetFileName(Path.GetDirectoryName(exe)) ?? "", Path.GetFileName(exe));
        var found = false;
        foreach (var name in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(name, writable: true);
            if (key?.GetValue("ExecutablePath") is not string path || !path.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) continue;
            key.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
            found = true;
        }
        return found;
    }

    public void Dispose()
    {
        _pointerMenu?.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
    }
}
