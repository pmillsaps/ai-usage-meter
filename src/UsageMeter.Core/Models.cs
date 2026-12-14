using System.Text.Json.Serialization;

namespace UsageMeter.Core;

/// <summary>One line on a card: a percentage with a bar, a plain value, or both.</summary>
/// <param name="IsLimit">True when this is a limit whose percentage may be temporarily unknown.</param>
public sealed record Metric(string Label, double? Percent = null, string? Value = null, DateTimeOffset? ResetsAt = null, bool IsLimit = false);

public enum ProviderStatus { Ok, Waiting, Error }

/// <summary>What a provider knew at one point in time.</summary>
public sealed record UsageSnapshot
{
    public ProviderStatus Status { get; init; } = ProviderStatus.Ok;
    public string? Plan { get; init; }
    public string? Account { get; init; }
    public IReadOnlyList<Metric> Metrics { get; init; } = [];
    public string? Note { get; init; }
    public string Source { get; init; } = "";
    /// <summary>When the numbers were measured, which can be well before they were read.</summary>
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>The fullest limit that hasn't reset since; this is the number shown in the tray.</summary>
    public Metric? Headline(DateTimeOffset now) =>
        Metrics.Where(m => m.Percent is not null && !(m.ResetsAt <= now)).MaxBy(m => m.Percent);

    /// <summary>The limits to show on the strip. <paramref name="turn"/> picks one when they take turns.</summary>
    public IReadOnlyList<Metric> ForStrip(StripLimits mode, int turn, DateTimeOffset now)
    {
        var limits = Metrics.Where(m => m.Percent is not null && !(m.ResetsAt <= now)).ToList();
        return mode switch
        {
            _ when limits.Count == 0 => [],
            StripLimits.All => limits,
            StripLimits.Rotate => [limits[turn % limits.Count]],
            _ => [limits.MaxBy(m => m.Percent)!],
        };
    }

    public static UsageSnapshot Waiting(string note, string source = "") =>
        new() { Status = ProviderStatus.Waiting, Note = note, Source = source };

    public static UsageSnapshot Failed(string note) => new() { Status = ProviderStatus.Error, Note = note };
}

public sealed class ProviderConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    /// <summary>Which provider implementation to use; see <see cref="ProviderCatalog"/>.</summary>
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Up to four characters for the taskbar badge.</summary>
    public string Badge { get; set; } = "";
    public string Color { get; set; } = "#E8825A";
    public bool Enabled { get; set; } = true;
    public Dictionary<string, string> Options { get; set; } = [];

    public string? Option(string key) =>
        Options.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
}

public interface IUsageProvider
{
    Task<UsageSnapshot> ReadAsync(ProviderConfig config, CancellationToken ct);
}

/// <summary>A problem the user can act on; the message is shown on the card as is.</summary>
public sealed class ProviderException(string message) : Exception(message);
