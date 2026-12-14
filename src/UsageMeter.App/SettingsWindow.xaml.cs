using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using UsageMeter.Core;

namespace UsageMeter.App;

/// <summary>Edits a copy of the settings; nothing changes until Save.</summary>
public partial class SettingsWindow : Window
{
    private readonly AppConfig _draft;
    private readonly ISecretProtector _protector;
    private readonly string _filePath;

    public event Action<AppConfig>? Saved;

    public SettingsWindow(AppConfig config, ISecretProtector protector, string filePath)
    {
        InitializeComponent();
        _draft = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(config, ConfigStore.Json), ConfigStore.Json)!;
        _protector = protector;
        _filePath = filePath;

        ShowWidget.IsChecked = _draft.ShowTaskbarWidget;
        WidgetAll.IsChecked = _draft.WidgetShowsAll;
        StartWithWindows.IsChecked = Autostart.Enabled;
        Notify.IsChecked = _draft.Notifications;
        AutoUpdate.IsChecked = _draft.AutoUpdate;
        Refresh.Text = _draft.RefreshMinutes.ToString();
        Warn.Text = _draft.WarnPercent.ToString();
        Critical.Text = _draft.CriticalPercent.ToString();
        FillList(_draft.Providers.FirstOrDefault());
    }

    private ProviderConfig? Selected => (List.SelectedItem as ListBoxItem)?.Tag as ProviderConfig;

    private void FillList(ProviderConfig? select)
    {
        List.Items.Clear();
        foreach (var p in _draft.Providers)
        {
            var item = new ListBoxItem
            {
                Tag = p, Opacity = p.Enabled ? 1 : 0.5, IsSelected = p == select,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new Ellipse { Width = 9, Height = 9, Fill = Palette.Brand(p), Margin = new(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = p.Enabled ? p.Name : $"{p.Name} (off)" },
                    },
                },
            };
            AutomationProperties.SetName(item, p.Name);
            List.Items.Add(item);
        }
        ShowForm();
    }

    private void OnSelect(object sender, SelectionChangedEventArgs e) => ShowForm();

    private void ShowForm()
    {
        Form.Children.Clear();
        if (Selected is not { } p)
        {
            Form.Children.Add(Muted(_draft.Providers.Count == 0 ? "No providers yet. Use Add provider to start." : "Choose a provider to edit it."));
            return;
        }
        var type = ProviderCatalog.Find(p.Type);
        Form.Children.Add(Muted(type?.Description ?? $"Unknown type \"{p.Type}\"."));

        var enabled = new CheckBox { Content = "Enabled", IsChecked = p.Enabled, Margin = new(0, 10, 0, 0) };
        enabled.Click += (_, _) => { p.Enabled = enabled.IsChecked == true; FillList(p); };
        Form.Children.Add(enabled);

        Field("Name", "", Box(p.Name, v => p.Name = v));
        Field("Badge", "Up to 4 characters, shown in the usage strip", Box(p.Badge, v => p.Badge = v.Trim(), maxLength: 4));
        Field("Color", "For example #10A37F", Box(p.Color, v => p.Color = v.Trim()));
        foreach (var f in type?.Fields ?? [])
            Field(f.Label, f.Hint, f.Secret ? SecretBox(p, f.Key) : Box(p.Options.GetValueOrDefault(f.Key, ""), v => SetOption(p, f.Key, v), f.Multiline));

        var result = Muted("");
        result.Margin = new(0, 10, 0, 0);
        var test = new Button { Content = "Test" };
        test.Click += async (_, _) =>
        {
            test.IsEnabled = false;
            result.Text = "Checking…";
            var monitor = new UsageMonitor(_protector);
            var copy = Copy(p);
            await monitor.RefreshAsync(new AppConfig { Providers = [copy] });
            result.Text = Describe(monitor.Latest(copy.Id)!);
            test.IsEnabled = true;
            result.UpdateLayout();
            result.BringIntoView();
        };
        var index = _draft.Providers.IndexOf(p);
        var up = new Button { Content = "Move up", Margin = new(8, 0, 0, 0), IsEnabled = index > 0 };
        up.Click += (_, _) => Move(p, index - 1);
        var down = new Button { Content = "Move down", Margin = new(8, 0, 0, 0), IsEnabled = index < _draft.Providers.Count - 1 };
        down.Click += (_, _) => Move(p, index + 1);
        var remove = new Button { Content = "Remove", Margin = new(8, 0, 0, 0) };
        remove.Click += (_, _) =>
        {
            _draft.Providers.Remove(p);
            FillList(_draft.Providers.ElementAtOrDefault(Math.Min(index, _draft.Providers.Count - 1)));
        };
        Form.Children.Add(new WrapPanel { Margin = new(0, 18, 0, 0), Children = { test, up, down, remove } });
        Form.Children.Add(result);
    }

    private static ProviderConfig Copy(ProviderConfig p) => new()
    {
        Id = p.Id, Type = p.Type, Name = p.Name, Badge = p.Badge, Color = p.Color, Options = new(p.Options),
    };

    private static string Describe(UsageSnapshot s)
    {
        var lines = s.Metrics.Select(m =>
            $"{m.Label}: " + string.Join(", ", new[] { m.Percent is { } x ? $"{x:0.#}%" : null, m.Value }.OfType<string>().DefaultIfEmpty("unknown")));
        return string.Join("\n", (s.Status == ProviderStatus.Ok ? lines.Prepend("It works.") : lines).Append(s.Note).OfType<string>());
    }

    private void Move(ProviderConfig p, int to)
    {
        _draft.Providers.Remove(p);
        _draft.Providers.Insert(to, p);
        FillList(p);
    }

    private static void SetOption(ProviderConfig p, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) p.Options.Remove(key);
        else p.Options[key] = value;
    }

    private void Field(string label, string hint, Control input)
    {
        AutomationProperties.SetName(input, label);
        Form.Children.Add(new TextBlock { Text = label, Margin = new(0, 12, 0, 4) });
        Form.Children.Add(input);
        if (hint.Length == 0) return;
        var note = Muted(hint);
        note.FontSize = 11;
        note.Margin = new(0, 3, 0, 0);
        Form.Children.Add(note);
    }

    private static TextBlock Muted(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Palette.Muted };

    private static TextBox Box(string value, Action<string> changed, bool multiline = false, int maxLength = 0)
    {
        var box = new TextBox { Text = value, MaxLength = maxLength };
        if (multiline)
        {
            box.AcceptsReturn = true;
            box.MinLines = 2;
        }
        box.TextChanged += (_, _) => changed(box.Text);
        return box;
    }

    /// <summary>Never shows a stored key. Environment references aren't secret, so they stay visible.</summary>
    private Control SecretBox(ProviderConfig p, string key)
    {
        var stored = p.Options.GetValueOrDefault(key, "");
        if (stored.Length > 0)
        {
            var clear = new Button { Content = Secrets.IsProtected(stored) ? "Key saved. Replace it" : $"Using {stored}. Replace it" };
            clear.Click += (_, _) => { p.Options.Remove(key); ShowForm(); };
            return clear;
        }
        var box = new PasswordBox();
        box.PasswordChanged += (_, _) => SetOption(p, key, Secrets.ForStorage(box.Password.Trim(), _protector));
        return box;
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = AddButton };
        foreach (var preset in ProviderCatalog.Presets)
        {
            var item = new MenuItem { Header = preset.Title };
            item.Click += (_, _) =>
            {
                var added = preset.ToConfig();
                _draft.Providers.Add(added);
                FillList(added);
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!Number(Refresh, 1, 1440, out var refresh) || !Number(Warn, 1, 100, out var warn) || !Number(Critical, 1, 100, out var critical)
            || warn > critical)
        {
            MessageBox.Show(this, "On the General tab: refresh must be 1 to 1440 minutes, and both percentages 1 to 100 with Warn no higher than Critical.", Title);
            return;
        }
        _draft.RefreshMinutes = refresh;
        _draft.WarnPercent = warn;
        _draft.CriticalPercent = critical;
        _draft.ShowTaskbarWidget = ShowWidget.IsChecked == true;
        _draft.WidgetShowsAll = WidgetAll.IsChecked == true;
        _draft.Notifications = Notify.IsChecked == true;
        _draft.AutoUpdate = AutoUpdate.IsChecked == true;
        if (Autostart.Enabled != (StartWithWindows.IsChecked == true)) Autostart.Enabled = StartWithWindows.IsChecked == true;
        Saved?.Invoke(_draft);
        Close();

        static bool Number(TextBox box, int min, int max, out int value) => int.TryParse(box.Text, out value) && value >= min && value <= max;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnOpenFile(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_filePath}\"") { UseShellExecute = false })?.Dispose();
}
