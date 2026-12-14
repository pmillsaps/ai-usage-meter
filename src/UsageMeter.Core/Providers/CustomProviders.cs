using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace UsageMeter.Core.Providers;

/// <summary>Reads any JSON web API using paths from the settings.</summary>
public sealed class HttpJsonProvider(HttpClient http) : IUsageProvider
{
    public async Task<UsageSnapshot> ReadAsync(ProviderConfig c, CancellationToken ct)
    {
        if (c.Option("url") is not { } url) return UsageSnapshot.Waiting("Add a URL in Settings.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ProviderException("The URL must start with https:// or http://.");
        var key = c.Option("apiKey");
        var headers = c.Option("headers") ?? "";
        // Plain http would put the key on the network in clear text; fine only on this PC.
        if (uri.Scheme == "http" && !uri.IsLoopback && (key is not null || headers.Length > 0))
            throw new ProviderException("Use https:// so the key isn't sent unencrypted.");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var line in headers.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) throw new ProviderException("Each header must look like  Name: value.");
            request.Headers.TryAddWithoutValidation(line[..colon].Trim(), line[(colon + 1)..].Trim().Replace("${apiKey}", key));
        }
        if (key is not null && !headers.Contains("${apiKey}")) request.Headers.Authorization = new("Bearer", key);

        var root = await HttpJson.SendAsync(http, request, uri.Host, ct).ConfigureAwait(false);
        return new UsageSnapshot { AsOf = DateTimeOffset.UtcNow, Source = uri.Host, Metrics = [Read(root, c)] };
    }

    internal static Metric Read(JsonElement root, ProviderConfig c)
    {
        var used = At("usedPath");
        var left = At("remainingPath");
        var limit = At("limitPath")
                    ?? (double.TryParse(c.Option("limit"), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null);
        // "Remaining" follows the limit's own period, while "used" may be all-time, so it wins when both exist.
        if (limit - left is { } spent) used = spent;
        var percent = At("percentPath") ?? (limit > 0 ? used / limit * 100 : null);
        if ((percent ?? used ?? left) is null)
            throw new ProviderException("None of the paths in Settings matched a number in the answer.");

        var unit = c.Option("unit");
        var value = (used, limit, left) switch
        {
            ({ } u, { } cap, _) => $"{Format.Amount(u, unit)} of {Format.Amount(cap, unit)}",
            (_, _, { } rest) => Format.Amount(rest, unit) + " left",
            ({ } u, _, _) => Format.Amount(u, unit) + " used",
            _ => null,
        };
        return new Metric(c.Option("label") ?? "Usage", percent, value,
            c.Option("resetPath") is { } p ? JsonPath.Time(root, p) : null, IsLimit: percent is not null);

        double? At(string option) => c.Option(option) is { } path ? JsonPath.Number(root, path) : null;
    }
}

/// <summary>
/// Runs a program that prints
/// <c>{"plan":"…","account":"…","note":"…","metrics":[{"label":"…","percent":42,"value":"…","resetsAt":1799020800}]}</c>.
/// </summary>
public sealed class CommandProvider : IUsageProvider
{
    public async Task<UsageSnapshot> ReadAsync(ProviderConfig c, CancellationToken ct)
    {
        if (c.Option("command") is not { } command) return UsageSnapshot.Waiting("Add a program in Settings.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(int.TryParse(c.Option("timeoutSeconds"), out var s) && s > 0 ? s : 30));

        using var process = ProcessRunner.Start(ProcessRunner.StartInfo(command, c.Option("arguments") ?? ""));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new ProviderException($"The program failed with exit code {process.ExitCode}. {(await errors).Split('\n')[0].Trim()}".Trim());
            return Parse(await output, Path.GetFileName(command));
        }
        finally { ProcessRunner.Kill(process); }
    }

    internal static UsageSnapshot Parse(string json, string source)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (JsonPath.Find(root, "metrics") is not { ValueKind: JsonValueKind.Array } list)
            throw new ProviderException("The program's output has no \"metrics\" list.");
        return new UsageSnapshot
        {
            Plan = JsonPath.Text(root, "plan"),
            Account = JsonPath.Text(root, "account"),
            Note = JsonPath.Text(root, "note"),
            AsOf = DateTimeOffset.UtcNow,
            Source = source,
            Metrics =
            [
                .. list.EnumerateArray().Select(m => new Metric(
                    JsonPath.Text(m, "label") ?? "Usage", JsonPath.Number(m, "percent"), JsonPath.Text(m, "value"),
                    JsonPath.Time(m, "resetsAt"), JsonPath.Number(m, "percent") is not null)),
            ],
        };
    }
}

internal static class ProcessRunner
{
    /// <summary>Batch files can't be started directly, so they go through cmd.exe.</summary>
    public static ProcessStartInfo StartInfo(string file, string arguments)
    {
        var batch = file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        return new(batch ? "cmd.exe" : file, batch ? $"/d /s /c \"\"{file}\" {arguments}\"" : arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
    }

    public static Process Start(ProcessStartInfo psi)
    {
        try { return Process.Start(psi)!; }
        catch (Win32Exception e) { throw new ProviderException($"Couldn't start {psi.FileName}: {e.Message}"); }
    }

    public static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
    }
}
