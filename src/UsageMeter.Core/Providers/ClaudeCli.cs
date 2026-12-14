using System.Text.Json;

namespace UsageMeter.Core.Providers;

/// <summary>
/// Asks the installed Claude Code CLI for the account's live plan limits (its <c>get_usage</c> control request,
/// the data behind <c>/usage</c>). The CLI uses its own sign-in, no prompt is sent, and no tokens are used.
/// Anthropic marks the answer's shape as experimental, so anything unexpected falls back to the local files.
/// </summary>
public static class ClaudeCli
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(40);

    // Hooks and MCP servers are for real sessions; a meter polling every few minutes must not set them off.
    private const string Arguments =
        "-p --input-format stream-json --output-format stream-json --verbose --no-session-persistence --strict-mcp-config " +
        "--settings \"{\\\"disableAllHooks\\\":true}\"";

    private static readonly string[] Requests =
    [
        """{"type":"control_request","request_id":"init","request":{"subtype":"initialize"}}""",
        """{"type":"control_request","request_id":"usage","request":{"subtype":"get_usage","skip_behaviors":true}}""",
    ];

    /// <summary>Null when the CLI is missing, signed out, or too old to know the request.</summary>
    public static async Task<UsageSnapshot?> ReadAsync(ProviderConfig config, CancellationToken ct)
    {
        if ((config.Option("executable") ?? FindExecutable()) is not { } exe) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        var psi = ProcessRunner.StartInfo(exe, Arguments);
        psi.RedirectStandardInput = true;
        psi.WorkingDirectory = Path.GetTempPath(); // away from any project's own settings
        if (config.Option("configDir") is { } dir) psi.Environment["CLAUDE_CONFIG_DIR"] = dir;
        using var process = ProcessRunner.Start(psi);
        JsonElement init = default;
        try
        {
            process.BeginErrorReadLine(); // drain it, or a chatty process blocks on a full pipe
            foreach (var request in Requests) await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

            while (await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
            {
                if (!line.Contains("\"control_response\"")) continue;
                using var doc = JsonDocument.Parse(line);
                var response = doc.RootElement.Clone();
                if (JsonPath.Text(response, "response.request_id") == "init") init = response;
                else return Parse(response, init, DateTimeOffset.UtcNow);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or JsonException) { }
        finally { ProcessRunner.Kill(process); }
        return null;
    }

    internal static UsageSnapshot? Parse(JsonElement usage, JsonElement init, DateTimeOffset now)
    {
        if (JsonPath.Find(usage, "response.response.rate_limits") is not { ValueKind: JsonValueKind.Object } limits) return null;
        var metrics = new List<Metric>();
        Add("5 hours", limits, "five_hour.");
        Add("7 days", limits, "seven_day.");
        Add("7 days, Opus", limits, "seven_day_opus.");
        Add("7 days, Sonnet", limits, "seven_day_sonnet.");
        if (JsonPath.Find(limits, "model_scoped") is { ValueKind: JsonValueKind.Array } models)
            foreach (var m in models.EnumerateArray()) Add($"7 days, {JsonPath.Text(m, "display_name")}", m, "");
        if (metrics.Count == 0) return null;

        return new UsageSnapshot
        {
            Plan = JsonPath.Text(usage, "response.response.subscription_type"),
            Account = JsonPath.Text(init, "response.response.account.email"),
            Metrics = metrics,
            AsOf = now,
            Source = "Claude Code CLI",
        };

        void Add(string label, JsonElement from, string prefix)
        {
            if (JsonPath.Number(from, prefix + "utilization") is { } used && metrics.All(m => m.Label != label))
                metrics.Add(new(label, used, null, JsonPath.Time(from, prefix + "resets_at"), IsLimit: true));
        }
    }

    public static string? FindExecutable()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(d => new[] { Path.Combine(d.Trim('"'), "claude.exe"), Path.Combine(d.Trim('"'), "claude.cmd") })
            .Prepend(local).FirstOrDefault(File.Exists);
    }
}
