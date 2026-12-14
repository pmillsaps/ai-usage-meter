using System.Text.Json;

namespace UsageMeter.Core.Providers;

/// <summary>
/// Claude Code plan limits, live from the CLI when it is signed in (<see cref="ClaudeCli"/>). Otherwise the newest of
/// two local files: the status line cache and the Claude desktop app's plan usage history. Token counts come from
/// the session transcripts. Login tokens are never read.
/// </summary>
public sealed class ClaudeCodeProvider(
    string? desktopHistory = null, TimeProvider? clock = null,
    Func<ProviderConfig, CancellationToken, Task<UsageSnapshot?>>? live = null) : IUsageProvider
{
    private const string FiveHours = "5 hours", SevenDays = "7 days";
    private const string SignInHint = "For live limits, right-click the usage strip and choose Account > Login.";
    private readonly TranscriptTokens _tokens = new();
    private readonly Func<ProviderConfig, CancellationToken, Task<UsageSnapshot?>> _live = live ?? ClaudeCli.ReadAsync;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly string _desktopHistory = desktopHistory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "plan-usage-history.json");

    public static string DefaultConfigDir =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    public static string DefaultCachePath => Path.Combine(DefaultConfigDir, "usage-cache.json");

    public async Task<UsageSnapshot> ReadAsync(ProviderConfig config, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var dir = config.Option("configDir") ?? DefaultConfigDir;
        var best = await _live(config, ct).ConfigureAwait(false) ?? ReadFiles(config, dir, now);

        var metrics = best.Metrics.ToList();
        var (five, week) = _tokens.Read(Path.Combine(dir, "projects"), now, ct);
        if (week.Total > 0)
        {
            metrics.Add(new("Tokens, last 5 hours", Value: Describe(five)));
            metrics.Add(new("Tokens, last 7 days", Value: Describe(week)));
        }
        return best with { Metrics = metrics };
    }

    private UsageSnapshot ReadFiles(ProviderConfig config, string dir, DateTimeOffset now)
    {
        var cache = ReadStatusLineCache(config.Option("usageCache") ?? Path.Combine(dir, "usage-cache.json"), now);
        // The desktop app has one account, so it only describes the default config folder.
        var history = config.Option("configDir") is null ? ReadDesktopHistory(_desktopHistory, now) : null;
        var best = new[] { cache, history }.OfType<UsageSnapshot>().MaxBy(r => r.AsOf);
        if (best is null) return UsageSnapshot.Waiting("No plan limits yet. " + SignInHint, "session transcripts");
        return now - best.AsOf > TimeSpan.FromHours(1) ? best with { Note = "This reading is old. " + SignInHint } : best;
    }

    private static string Describe(TokenCount c) =>
        c.Total == 0 ? "none" : $"{Format.Tokens(c.Fresh)} + {Format.Tokens(c.Cached)} cached";

    internal static UsageSnapshot? ReadStatusLineCache(string path, DateTimeOffset now)
    {
        if (ReadJson(path) is not { } root
            || JsonPath.Find(root, "rate_limits") is not { ValueKind: JsonValueKind.Object } limits) return null;
        var asOf = JsonPath.Time(root, "fetchedAt") ?? File.GetLastWriteTimeUtc(path);

        var metrics = new List<Metric>
        {
            Window(FiveHours, TimeSpan.FromHours(5), "five_hour"),
            Window(SevenDays, TimeSpan.FromDays(7), "seven_day"),
        };
        if (JsonPath.Number(limits, "spend_limit.used_percentage") is { } spend)
        {
            var value = JsonPath.Number(limits, "spend_limit.used_usd") is { } used && JsonPath.Number(limits, "spend_limit.limit_usd") is { } cap
                ? $"{Format.Amount(used, "$")} of {Format.Amount(cap, "$")}" : null;
            metrics.Add(new("Spend limit", spend, value, JsonPath.Time(limits, "spend_limit.resets_at"), IsLimit: true));
        }
        return new UsageSnapshot { Metrics = metrics, AsOf = asOf, Source = "Claude Code status line" };

        Metric Window(string label, TimeSpan length, string key)
        {
            var reset = JsonPath.Time(limits, key + ".resets_at");
            var expired = reset is { } r ? r <= now : now - asOf >= length;
            return expired
                ? new Metric(label, IsLimit: true)
                : new Metric(label, JsonPath.Number(limits, key + ".used_percentage"), null, reset, IsLimit: true);
        }
    }

    internal static UsageSnapshot? ReadDesktopHistory(string path, DateTimeOffset now)
    {
        if (ReadJson(path) is not { } root
            || JsonPath.Find(root, "samples") is not { ValueKind: JsonValueKind.Array } samples || samples.GetArrayLength() == 0) return null;
        var last = samples.EnumerateArray().MaxBy(s => JsonPath.Number(s, "t") ?? 0);
        if (JsonPath.Time(last, "t") is not { } asOf) return null;

        // This file has no reset times, so a reading older than its window says nothing about now.
        var age = now - asOf;
        return new UsageSnapshot
        {
            AsOf = asOf,
            Source = "Claude desktop app",
            Metrics =
            [
                new(FiveHours, age < TimeSpan.FromHours(5) ? JsonPath.Number(last, "u.fh") : null, IsLimit: true),
                new(SevenDays, age < TimeSpan.FromDays(7) ? JsonPath.Number(last, "u.sd") : null, IsLimit: true),
            ],
        };
    }

    private static JsonElement? ReadJson(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.Clone();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

/// <summary>The app's own status line command: saves the limits Claude Code pipes in, and returns a short line to show.</summary>
public static class StatusLineCapture
{
    public static string Run(string input, string cachePath, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(input.TrimStart('﻿'));
        var root = doc.RootElement;
        var line = JsonPath.Text(root, "model.display_name") ?? "Claude";
        if (JsonPath.Find(root, "rate_limits") is not { ValueKind: JsonValueKind.Object } limits) return line;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cachePath))!);
        AtomicFile.Write(cachePath, $"{{\"fetchedAt\":{now.ToUnixTimeMilliseconds()},\"rate_limits\":{limits.GetRawText()}}}");
        return $"{line}  5h {Show("five_hour")} · 7d {Show("seven_day")}";

        string Show(string key) => JsonPath.Number(limits, key + ".used_percentage") is { } p ? $"{p:0}%" : "--";
    }
}
