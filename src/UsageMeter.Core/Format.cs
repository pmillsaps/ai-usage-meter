using System.Globalization;

namespace UsageMeter.Core;

public static class Format
{
    public static string Tokens(long n) => n switch
    {
        >= 1_000_000_000 => (n / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + "B",
        >= 1_000_000 => (n / 1e6).ToString("0.0", CultureInfo.CurrentCulture) + "M",
        >= 1_000 => (n / 1e3).ToString("0", CultureInfo.CurrentCulture) + "K",
        _ => n.ToString(CultureInfo.CurrentCulture),
    };

    public static string Amount(double value, string? unit) => unit switch
    {
        null or "" => value.ToString("#,##0.##", CultureInfo.CurrentCulture),
        "$" or "€" or "£" or "¥" => unit + value.ToString("#,##0.00", CultureInfo.CurrentCulture),
        _ => $"{value.ToString("#,##0.##", CultureInfo.CurrentCulture)} {unit}",
    };

    /// <summary>A label short enough for the strip: "5 hours" becomes "5h", "7 days, Opus" becomes "7d Opus".</summary>
    public static string Short(string label)
    {
        var s = System.Text.RegularExpressions.Regex.Replace(label, @"(\d+) (minute|hour|day)s?", m => m.Groups[1].Value + m.Groups[2].Value[0]);
        s = s.Replace("Premium requests", "premium").Replace("Credit limit", "credits").Replace("This month", "month").Replace(", ", " ").Replace(": ", " ");
        return s.Length > 12 ? s[..11] + "…" : s;
    }

    public static string Span(TimeSpan t)
    {
        if (t < TimeSpan.FromMinutes(1)) return "<1m";
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h";
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : $"{t.Minutes}m";
    }

    public static string Reset(DateTimeOffset at, DateTimeOffset now)
    {
        if (at <= now) return "has reset";
        var local = at.AddSeconds(30).ToLocalTime(); // nearest minute: services report 6:49:59.9 for 6:50
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        var when = (local.Date - now.ToLocalTime().Date).Days switch
        {
            0 => time,
            1 => "tomorrow " + time,
            < 7 => $"{local:ddd} {time}",
            _ => local.ToString("MMM d", CultureInfo.CurrentCulture),
        };
        return $"resets {when} ({Span(at - now)})";
    }

    public static string Ago(DateTimeOffset at, DateTimeOffset now) =>
        now - at < TimeSpan.FromMinutes(1) ? "just now" : $"{Span(now - at)} ago";
}
