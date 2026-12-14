using System.Globalization;
using System.Net;
using System.Text.Json;

namespace UsageMeter.Core.Providers;

/// <summary>Adds up this calendar month's daily cost buckets (UTC, as both services bill).</summary>
public abstract class CostProvider(HttpClient http, TimeProvider? clock) : IUsageProvider
{
    private const int MaxPages = 20;

    protected abstract string ServiceName { get; }
    protected abstract string Url(DateTimeOffset monthStart);
    protected abstract void Authorize(HttpRequestMessage request, string key);
    /// <summary>Dollars in one entry of a bucket's results.</summary>
    protected abstract double Dollars(JsonElement result);

    public async Task<UsageSnapshot> ReadAsync(ProviderConfig config, CancellationToken ct)
    {
        if (config.Option("apiKey") is not { } key) return UsageSnapshot.Waiting("Add an organization admin key in Settings.");
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var start = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);

        double total = 0;
        string? page = null;
        var pages = 0;
        do
        {
            if (pages++ == MaxPages) throw new ProviderException($"{ServiceName} returned too many pages, so the total would be too low.");
            using var request = new HttpRequestMessage(HttpMethod.Get, Url(start) + (page is null ? "" : "&page=" + Uri.EscapeDataString(page)));
            Authorize(request, key);
            var root = await HttpJson.SendAsync(http, request, ServiceName, ct).ConfigureAwait(false);
            if (JsonPath.Find(root, "data") is not { ValueKind: JsonValueKind.Array } buckets) throw new JsonException();
            foreach (var bucket in buckets.EnumerateArray())
                if (JsonPath.Find(bucket, "results") is { ValueKind: JsonValueKind.Array } results)
                    total += results.EnumerateArray().Sum(Dollars);
            page = JsonPath.Find(root, "has_more") is { ValueKind: JsonValueKind.True } ? JsonPath.Text(root, "next_page") : null;
        } while (page is not null);

        double? budget = double.TryParse(config.Option("monthlyBudget"), NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && b > 0 ? b : null;
        var value = Format.Amount(total, "$") + (budget is { } cap ? $" of {Format.Amount(cap, "$")}" : "");
        return new UsageSnapshot
        {
            AsOf = now,
            Source = $"{ServiceName} cost report",
            Metrics = [new("This month", total / budget * 100, value, start.AddMonths(1), IsLimit: budget is not null)],
        };
    }
}

public sealed class OpenAiCostProvider(HttpClient http, TimeProvider? clock = null) : CostProvider(http, clock)
{
    protected override string ServiceName => "OpenAI";
    protected override string Url(DateTimeOffset start) =>
        $"https://api.openai.com/v1/organization/costs?start_time={start.ToUnixTimeSeconds()}&bucket_width=1d&limit=31";
    protected override void Authorize(HttpRequestMessage r, string key) => r.Headers.Authorization = new("Bearer", key);
    protected override double Dollars(JsonElement result) => JsonPath.Number(result, "amount.value") ?? 0;
}

public sealed class AnthropicCostProvider(HttpClient http, TimeProvider? clock = null) : CostProvider(http, clock)
{
    protected override string ServiceName => "Anthropic";
    protected override string Url(DateTimeOffset start) =>
        $"https://api.anthropic.com/v1/organizations/cost_report?starting_at={start:yyyy-MM-dd}T00:00:00Z&bucket_width=1d&limit=31";
    protected override void Authorize(HttpRequestMessage r, string key)
    {
        r.Headers.Add("x-api-key", key);
        r.Headers.Add("anthropic-version", "2023-06-01");
    }
    // Amounts are decimal strings in cents.
    protected override double Dollars(JsonElement result) => (JsonPath.Number(result, "amount") ?? 0) / 100;
}

internal static class HttpJson
{
    public static async Task<JsonElement> SendAsync(HttpClient http, HttpRequestMessage request, string name, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ProviderException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => $"{name} rejected the key (401). Check it in Settings.",
                HttpStatusCode.Forbidden => $"{name} says this key isn't allowed to read usage (403).",
                HttpStatusCode.TooManyRequests => $"{name} is limiting requests (429). It will be tried again at the next refresh.",
                _ => $"{name} answered with an error ({(int)response.StatusCode}).",
            });
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return doc.RootElement.Clone();
    }
}
