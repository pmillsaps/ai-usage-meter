using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace UsageMeter.Core.Providers;

/// <summary>
/// GitHub Copilot's monthly allowances (premium requests, and chat and completions on the free plan), from the same
/// quota feed the Copilot editor extensions read. Signs in with the GitHub CLI's login unless a token is given.
/// </summary>
public sealed class CopilotProvider(HttpClient http) : IUsageProvider
{
    private const string Url = "https://api.github.com/copilot_internal/user";

    public async Task<UsageSnapshot> ReadAsync(ProviderConfig config, CancellationToken ct)
    {
        var token = config.Option("token") ?? await GhTokenAsync(config.Option("executable") ?? "gh", config.Option("account"), ct).ConfigureAwait(false);
        if (token is null)
            return UsageSnapshot.Waiting("Sign in with the GitHub CLI (gh auth login), or add a token in Settings.");

        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.Authorization = new("token", token);
        request.Headers.UserAgent.ParseAdd("AIUsageMeter");
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return UsageSnapshot.Failed("This GitHub account has no Copilot subscription.");
        if (!response.IsSuccessStatusCode)
            throw new ProviderException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "GitHub rejected the sign-in (401). Run gh auth login, or check the token.",
                HttpStatusCode.Forbidden => "GitHub refused to show Copilot usage for this sign-in (403).",
                _ => $"GitHub answered with an error ({(int)response.StatusCode}).",
            });
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Parse(JsonDocument.Parse(body).RootElement, DateTimeOffset.UtcNow);
    }

    /// <summary>The GitHub CLI's token for an account (blank = its active one). It never leaves this process.</summary>
    private static async Task<string?> GhTokenAsync(string gh, string? account, CancellationToken ct)
    {
        var psi = ProcessRunner.StartInfo(gh, account is null ? "auth token" : $"auth token --user \"{account}\"");
        Process p;
        try { p = ProcessRunner.Start(psi); }
        catch (ProviderException) { throw new ProviderException("The GitHub CLI (gh) isn't installed. Install it, or add a token in Settings."); }
        using (p)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var output = await p.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return p.ExitCode == 0 && output.Trim() is { Length: > 0 } t ? t : null;
            }
            finally { ProcessRunner.Kill(p); }
        }
    }

    public static UsageSnapshot Parse(JsonElement root, DateTimeOffset now)
    {
        var reset = Date(JsonPath.Text(root, "quota_reset_date_utc") ?? JsonPath.Text(root, "quota_reset_date")
                         ?? JsonPath.Text(root, "limited_user_reset_date"));
        var metrics = new List<Metric>();

        // Paid plans: a snapshot per allowance; unlimited ones are left out.
        if (JsonPath.Find(root, "quota_snapshots") is { ValueKind: JsonValueKind.Object } snapshots)
            foreach (var (key, label) in new[] { ("premium_interactions", "Premium requests"), ("chat", "Chat"), ("completions", "Completions") })
            {
                if (JsonPath.Find(snapshots, key) is not { ValueKind: JsonValueKind.Object } q || JsonPath.Find(q, "unlimited") is { ValueKind: JsonValueKind.True }) continue;
                var total = JsonPath.Number(q, "entitlement");
                var left = JsonPath.Number(q, "remaining");
                if (total is not > 0 || left is null) continue;
                var used = total.Value - left.Value;
                var percent = JsonPath.Number(q, "percent_remaining") is { } pr ? 100 - pr : used / total.Value * 100;
                metrics.Add(new(label, Math.Max(0, percent), $"{Count(used)} of {Count(total.Value)}", reset, IsLimit: true));
            }

        // Free plan: what's left of fixed monthly amounts.
        if (metrics.Count == 0 && JsonPath.Find(root, "monthly_quotas") is { ValueKind: JsonValueKind.Object } monthly)
            foreach (var (key, label) in new[] { ("chat", "Chat"), ("completions", "Completions") })
                if (JsonPath.Number(monthly, key) is > 0 and var total && JsonPath.Number(root, $"limited_user_quotas.{key}") is { } left)
                {
                    var used = total - left;
                    metrics.Add(new(label, used / total * 100, $"{Count(used)} of {Count(total)}", reset, IsLimit: true));
                }

        return new UsageSnapshot
        {
            AsOf = now,
            Source = "GitHub Copilot",
            // Both Free and Pro report copilot_plan "individual"; the SKU tells them apart.
            Plan = JsonPath.Text(root, "access_type_sku")?.StartsWith("free", StringComparison.OrdinalIgnoreCase) == true ? "Free"
                : JsonPath.Text(root, "copilot_plan") is { } plan ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(plan.Replace('_', ' ')) : null,
            Account = JsonPath.Text(root, "login"),
            Metrics = metrics.Count > 0 ? metrics : [new("Premium requests", Value: "unlimited")],
        };
    }

    private static string Count(double n) => n.ToString("#,0", CultureInfo.CurrentCulture);

    private static DateTimeOffset? Date(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
