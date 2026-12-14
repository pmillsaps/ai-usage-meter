using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using UsageMeter.Core;
using UsageMeter.Core.Providers;

namespace UsageMeter.App;

/// <summary>Encrypts with Windows' per-user key: useless on another PC or to another user.</summary>
public sealed class DpapiProtector : ISecretProtector
{
    public string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));

    public string Unprotect(string cipher) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), null, DataProtectionScope.CurrentUser));
}

public static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "AIUsageMeter";
    private static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return key?.GetValue(Name) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            if (value) key.SetValue(Name, Command);
            else key.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}

/// <summary>Signing in and out is left to each tool's own command, in a terminal the user can see.</summary>
public static class AccountCommands
{
    public static bool Supports(ProviderConfig p) => p.Type is "claude-code" or "codex";

    /// <param name="done">Called on the UI thread once the terminal is closed.</param>
    public static void Run(ProviderConfig p, bool signIn, Action done)
    {
        var claude = p.Type == "claude-code";
        var exe = p.Option("executable") ?? (claude ? ClaudeCli.FindExecutable() : CodexProvider.FindExecutable());
        if (exe is null)
        {
            MessageBox.Show($"The {(claude ? "claude" : "codex")} command isn't installed, or couldn't be found.", "AI Usage Meter");
            return;
        }
        var arguments = claude ? (signIn ? "auth login" : "auth logout") : signIn ? "login" : "logout";
        var psi = new ProcessStartInfo("cmd.exe", $"/d /s /c \"\"{exe}\" {arguments} & pause\"") { UseShellExecute = false };
        if (claude && p.Option("configDir") is { } dir) psi.Environment["CLAUDE_CONFIG_DIR"] = dir;
        if (!claude && p.Option("codexHome") is { } home) psi.Environment["CODEX_HOME"] = home;
        if (Process.Start(psi) is not { } terminal) return;
        terminal.EnableRaisingEvents = true;
        terminal.Exited += (_, _) =>
        {
            terminal.Dispose();
            Application.Current?.Dispatcher.BeginInvoke(done);
        };
    }
}

internal static class Pixels
{
    public static PixelRect ToPixels(this System.Drawing.Rectangle r) => new(r.Left, r.Top, r.Right, r.Bottom);
}

public static class Palette
{
    public static readonly Brush Warn = Frozen(Color.FromRgb(0xF2, 0xB8, 0x4B));
    public static readonly Brush Critical = Frozen(Color.FromRgb(0xF2, 0x6D, 0x6D));

    public static Brush Text => (Brush)Application.Current.Resources["TextBrush"];
    public static Brush Muted => (Brush)Application.Current.Resources["MutedBrush"];
    public static Brush Card => (Brush)Application.Current.Resources["CardBrush"];
    public static Brush Line => (Brush)Application.Current.Resources["LineBrush"];

    public static Color Parse(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch (FormatException) { return Colors.Gray; }
    }

    public static Brush Brand(ProviderConfig p) => Frozen(Parse(p.Color));

    /// <summary>Warning colors above the thresholds, otherwise the given brush.</summary>
    public static Brush ForLevel(AppConfig c, double percent, Brush normal) =>
        percent >= c.CriticalPercent ? Critical : percent >= c.WarnPercent ? Warn : normal;

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

internal static partial class Native
{
    public const int GWL_STYLE = -16, WS_CAPTION = 0xC00000, GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    public const uint SWP_NOSIZE = 1, SWP_NOACTIVATE = 0x10;
    public const uint EVENT_SYSTEM_FOREGROUND = 3;
    public static readonly nint HWND_TOPMOST = -1;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly PixelRect ToPixels() => new(Left, Top, Right, Bottom);
        public readonly bool Contains(RECT r) => Left <= r.Left && Top <= r.Top && Right >= r.Right && Bottom >= r.Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int Size;
        public RECT Monitor, Work;
        public uint Flags;
    }

    public delegate void WinEventProc(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FindWindowEx(nint parent, nint after, string cls, string? title);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(nint hwnd, out RECT rect);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static partial nint GetWindowLongPtr(nint hwnd, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static partial nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetClassName(nint hwnd, [Out] char[] name, int max);
    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint hwnd, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(nint monitor, ref MONITORINFO info);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(nint icon);
    [LibraryImport("user32.dll")]
    public static partial nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint process, uint thread, uint flags);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnhookWinEvent(nint hook);

    /// <summary>True when a game, video or presentation covers the whole monitor that holds <paramref name="strip"/>.</summary>
    public static bool IsCoveredByFullScreen(nint strip)
    {
        var window = GetForegroundWindow();
        if (window == 0 || window == strip || !GetWindowRect(window, out var rect)) return false;
        // A maximized window covers the whole monitor too when there is no taskbar on it, but it keeps its title bar.
        if ((GetWindowLongPtr(window, GWL_STYLE) & WS_CAPTION) == WS_CAPTION) return false;
        var name = new char[64];
        var cls = new string(name, 0, GetClassName(window, name, name.Length));
        if (cls is "Progman" or "WorkerW" or "XamlExplorerHostIslandWindow" or "Windows.UI.Core.CoreWindow") return false; // desktop, Alt+Tab, Start
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfo(MonitorFromWindow(strip, 2), ref info) && rect.Contains(info.Monitor);
    }
}
