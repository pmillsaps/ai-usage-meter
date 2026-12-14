using System.Globalization;
using System.Text.Json;

namespace UsageMeter.Core.Providers;

/// <summary>
/// Asks the installed Codex CLI (<c>codex app-server</c>, JSON-RPC over stdio) for the account's limits.
/// Codex uses its own sign-in, so this never touches auth.json.
/// </summary>
public sealed class CodexProvider : IUsageProvider
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(40);

    private static readonly string[] Requests =
    [
        """{"id":1,"method":"initialize","params":{"clientInfo":{"name":"ai-usage-meter","title":"AI Usage Meter","version":"1.0.0"}}}""",
        """{"method":"initialized"}""",
        """{"id":2,"method":"account/rateLimits/read"}""",
        """{"id":3,"method":"account/read","params":{"refreshToken":false}}""",
        """{"id":4,"method":"account/usage/read"}""",
    ];

    public async Task<UsageSnapshot> ReadAsync(ProviderConfig config, CancellationToken ct)
    {
        var exe = config.Option("executable") ?? FindExecutable()
                  ?? throw new ProviderException("Couldn't find codex.exe. Install Codex, or set its path in Settings.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        var psi = ProcessRunner.StartInfo(exe, "app-server");
        psi.RedirectStandardInput = true;
        if (config.Option("codexHome") is { } home) psi.Environment["CODEX_HOME"] = home;
        using var process = ProcessRunner.Start(psi);
        var replies = new Dictionary<int, JsonElement>();
        try
        {
            process.BeginErrorReadLine(); // drain it, or a chatty process blocks on a full pipe
            foreach (var request in Requests) await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

            while (replies.Count < 4 && await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith('{')) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                // Skip notifications, and requests Codex makes of us.
                if (!root.TryGetProperty("method", out _) && JsonPath.Number(root, "id") is { } id) replies[(int)id] = root.Clone();
            }
        }
        catch (OperationCanceledException) when (replies.ContainsKey(2)) { } // the limits arrived; the extras are optional
        catch (IOException) { } // it exited early; Parse reports that
        finally { ProcessRunner.Kill(process); }
        return Parse(replies.GetValueOrDefault(2), replies.GetValueOrDefault(3), replies.GetValueOrDefault(4), DateTimeOffset.UtcNow);
    }

    internal static UsageSnapshot Parse(JsonElement limits, JsonElement account, JsonElement usage, DateTimeOffset now)
    {
        if (limits.ValueKind != JsonValueKind.Object) throw new ProviderException("Codex closed without answering.");
        if (JsonPath.Text(limits, "error.message") is { } error) throw new ProviderException($"Codex: {error}");

        var metrics = new List<Metric>();
        if (JsonPath.Find(limits, "result.rateLimitsByLimitId") is { ValueKind: JsonValueKind.Object } byId && byId.EnumerateObject().Any())
        {
            foreach (var limit in byId.EnumerateObject())
                AddLimit(limit.Value, limit.Name == "codex" ? "" : (JsonPath.Text(limit.Value, "limitName") ?? limit.Name) + ": ");
        }
        else if (JsonPath.Find(limits, "result.rateLimits") is { } single) AddLimit(single, "");
        var hasLimits = metrics.Any(m => m.IsLimit);

        if (JsonPath.Find(usage, "result.dailyUsageBuckets") is { ValueKind: JsonValueKind.Array } days)
        {
            // Codex publishes these totals days late, so say how far they go rather than showing a false zero for today.
            var weekAgo = now.ToLocalTime().Date.AddDays(-6);
            var recent = days.EnumerateArray()
                .Select(d => (Day: DateTime.TryParse(JsonPath.Text(d, "startDate"), CultureInfo.InvariantCulture, out var s) ? s : default, Tokens: JsonPath.Number(d, "tokens") ?? 0))
                .Where(d => d.Day >= weekAgo).ToList();
            if (recent.Count > 0)
                metrics.Add(new("Tokens, last 7 days", Value: $"{Format.Tokens((long)recent.Sum(d => d.Tokens))} (to {recent.Max(d => d.Day):MMM d})"));
        }

        return new UsageSnapshot
        {
            Plan = JsonPath.Text(limits, "result.rateLimits.planType") ?? JsonPath.Text(account, "result.account.planType"),
            Account = JsonPath.Text(account, "result.account.email"),
            Metrics = metrics,
            AsOf = now,
            Source = "Codex CLI",
            Note = hasLimits ? null : "This account reports no usage limits.",
        };

        void AddLimit(JsonElement limit, string prefix)
        {
            foreach (var key in new[] { "primary", "secondary" })
                if (JsonPath.Number(limit, key + ".usedPercent") is { } pct)
                    metrics.Add(new(prefix + WindowName(JsonPath.Number(limit, key + ".windowDurationMins")), pct, null,
                        JsonPath.Time(limit, key + ".resetsAt"), IsLimit: true));

            if (JsonPath.Number(limit, "individualLimit.limit") is { } cap and > 0)
            {
                var used = JsonPath.Number(limit, "individualLimit.used") ?? 0;
                metrics.Add(new(prefix + "Credit limit", used / cap * 100, $"{used:#,##0} of {Format.Amount(cap, "credits")}",
                    JsonPath.Time(limit, "individualLimit.resetsAt"), IsLimit: true));
            }
            if (JsonPath.Number(limit, "credits.balance") is { } balance and > 0)
                metrics.Add(new(prefix + "Credit balance", Value: Format.Amount(balance, null)));
        }
    }

    internal static string WindowName(double? minutes)
    {
        return minutes switch
        {
            null => "Limit",
            < 60 => Plural(minutes.Value, "minute"),
            < 1440 => Plural(minutes.Value / 60, "hour"),
            _ => Plural(minutes.Value / 1440, "day"),
        };
        static string Plural(double n, string unit) => Math.Round(n) == 1 ? $"1 {unit}" : $"{n:0} {unit}s";
    }

    public static string? FindExecutable()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in new[] { "codex.exe", "codex.cmd" })
            {
                var path = Path.Combine(dir.Trim('"'), name);
                if (File.Exists(path)) return path;
            }
        // The Codex desktop app keeps its CLI in a folder that changes with every update.
        var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
        return Directory.Exists(bin)
            ? new DirectoryInfo(bin).EnumerateFiles("codex.exe", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .MaxBy(f => f.LastWriteTimeUtc)?.FullName
            : null;
    }
}
