using System.Text.Json;

namespace UsageMeter.Core;

public sealed record Alert(ProviderConfig Provider, Metric Metric, bool Critical);

/// <summary>Reads every enabled provider and keeps the latest result of each.</summary>
public sealed class UsageMonitor(ISecretProtector? protector, Func<string, IUsageProvider?>? factory = null)
{
    private readonly Func<string, IUsageProvider?> _factory = factory ?? (t => ProviderCatalog.Find(t)?.Create());
    private readonly Dictionary<string, (string Type, IUsageProvider Provider)> _providers = [];
    private readonly Dictionary<string, UsageSnapshot> _latest = [];
    private readonly Dictionary<string, (int Level, DateTimeOffset? Reset)> _alerted = [];
    private readonly Lock _lock = new();

    public UsageSnapshot? Latest(string id)
    {
        lock (_lock) return _latest.GetValueOrDefault(id);
    }

    /// <summary>Providers run side by side, so one slow service doesn't hold up the rest.</summary>
    public Task RefreshAsync(AppConfig config, Action<ProviderConfig>? updated = null, CancellationToken ct = default) =>
        Task.WhenAll(config.Active.ToList().Select(async p =>
        {
            var snapshot = await ReadAsync(p, ct).ConfigureAwait(false);
            lock (_lock) _latest[p.Id] = snapshot;
            updated?.Invoke(p);
        }));

    private async Task<UsageSnapshot> ReadAsync(ProviderConfig p, CancellationToken ct)
    {
        try
        {
            IUsageProvider provider;
            lock (_lock)
            {
                if (!_providers.TryGetValue(p.Id, out var entry) || entry.Type != p.Type)
                {
                    var created = _factory(p.Type) ?? throw new ProviderException($"Unknown provider type \"{p.Type}\".");
                    _providers[p.Id] = entry = (p.Type, created);
                }
                provider = entry.Provider;
            }
            var resolved = Secrets.Resolve(p, protector);
            return await Task.Run(() => provider.ReadAsync(resolved, ct), ct).ConfigureAwait(false);
        }
        catch (ProviderException e) { return UsageSnapshot.Failed(e.Message); }
        catch (HttpRequestException e) { return UsageSnapshot.Failed($"Couldn't reach the service: {e.Message}"); }
        catch (OperationCanceledException) { return UsageSnapshot.Failed("Timed out."); }
        catch (JsonException) { return UsageSnapshot.Failed("The answer wasn't in the expected format."); }
        catch (Exception e) { return UsageSnapshot.Failed(e.Message); }
    }

    /// <summary>Alerts not raised yet: one per level, per metric, per limit period.</summary>
    public List<Alert> TakeAlerts(AppConfig config, DateTimeOffset now)
    {
        var alerts = new List<Alert>();
        lock (_lock)
        {
            foreach (var p in config.Active)
            {
                if (!_latest.TryGetValue(p.Id, out var s)) continue;
                foreach (var m in s.Metrics)
                {
                    if (m.Percent is not { } pct || m.ResetsAt <= now) continue;
                    var key = $"{p.Id}|{m.Label}";
                    var level = pct >= config.CriticalPercent ? 2 : pct >= config.WarnPercent ? 1 : 0;
                    var (last, reset) = _alerted.GetValueOrDefault(key);
                    // Servers jitter reset times by a second or so; only a real move means a new period.
                    if (m.ResetsAt - reset > TimeSpan.FromMinutes(5)) last = 0;
                    if (level > last) alerts.Add(new(p, m, level == 2));
                    _alerted[key] = (level == 0 ? 0 : Math.Max(level, last), m.ResetsAt);
                }
            }
        }
        return alerts;
    }

    /// <summary>The pinned provider, or else the one closest to its limit.</summary>
    public ProviderConfig? Headline(AppConfig config, DateTimeOffset now) =>
        config.Active.FirstOrDefault(p => p.Id == config.PinnedProviderId)
        ?? config.Active.OrderByDescending(p => Latest(p.Id)?.Headline(now)?.Percent ?? -1).FirstOrDefault();
}
