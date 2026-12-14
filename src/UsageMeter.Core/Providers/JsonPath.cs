using System.Globalization;
using System.Text.Json;

namespace UsageMeter.Core.Providers;

/// <summary>Dotted paths such as <c>balance_infos[0].total_balance</c>. Anything missing gives null.</summary>
public static class JsonPath
{
    public static JsonElement? Find(JsonElement root, string path)
    {
        var current = root;
        foreach (var part in path.Replace("[", ".[").Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is ['[', .. var inner, ']'])
            {
                if (current.ValueKind != JsonValueKind.Array || !int.TryParse(inner, out var i)
                    || i < 0 || i >= current.GetArrayLength()) return null;
                current = current[i];
            }
            else if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current)) return null;
        }
        return current.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : current;
    }

    /// <summary>Numbers, including those sent as strings, which billing APIs often do.</summary>
    public static double? Number(JsonElement root, string path) => Find(root, path) switch
    {
        { ValueKind: JsonValueKind.Number } e => e.GetDouble(),
        { ValueKind: JsonValueKind.String } e when double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            && double.IsFinite(d) => d,
        _ => null,
    };

    public static string? Text(JsonElement root, string path) =>
        Find(root, path) is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;

    public static DateTimeOffset? Time(JsonElement root, string path)
    {
        if (Number(root, path) is { } n)
        {
            if (n is <= 0 or > 2e14) return null;
            return n > 1e11 ? DateTimeOffset.FromUnixTimeMilliseconds((long)n) : DateTimeOffset.FromUnixTimeSeconds((long)n);
        }
        return DateTimeOffset.TryParse(Text(root, path), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
    }
}
