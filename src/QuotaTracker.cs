using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mesh;
using Tally;

namespace Gate;

public enum QuotaDecision { Allowed, Exceeded }

public sealed record QuotaCheck(QuotaDecision Decision, QuotaSnapshot Snapshot);

/// <summary>
/// Checks quotas against Tally without a database round-trip per request: usage is cached briefly, local admissions are added immediately
/// (so a burst can't overshoot between refreshes), and Tally's threshold events mark a tenant exhausted instantly.
/// </summary>
public interface IQuotaTracker
{
    /// <summary>Reserves <paramref name="cost"/> units if they fit under the limit (soft quotas always fit). Call <see cref="Release"/> if the request then fails.</summary>
    Task<QuotaCheck> TryReserveAsync(string tenantId, QuotaRule rule, decimal cost, CancellationToken cancellationToken = default);
    void Release(string tenantId, QuotaRule rule, decimal cost);
    Task<QuotaSnapshot> GetAsync(string tenantId, QuotaRule rule, CancellationToken cancellationToken = default);
}

internal sealed class QuotaTracker(IUsageQuery usage, IOptions<GateOptions> options, TimeProvider time, ILogger<QuotaTracker> logger) : IQuotaTracker
{
    private sealed class Entry { public decimal Base; public decimal Local; public DateTimeOffset FetchedAt; public bool Exhausted; public readonly Lock Gate = new(); }
    private readonly ConcurrentDictionary<(string Tenant, string Metric, DateTimeOffset PeriodStart), Entry> _entries = new();

    public async Task<QuotaCheck> TryReserveAsync(string tenantId, QuotaRule rule, decimal cost, CancellationToken ct = default)
    {
        var (entry, period) = await Load(tenantId, rule, ct);
        lock (entry.Gate)
        {
            var used = entry.Base + entry.Local;
            var fits = rule.Soft || (!entry.Exhausted && used + cost <= rule.Limit);
            if (fits) entry.Local += cost;
            return new QuotaCheck(fits ? QuotaDecision.Allowed : QuotaDecision.Exceeded, new QuotaSnapshot(rule.MetricKey, rule.Limit, entry.Base + entry.Local, period.End));
        }
    }

    public void Release(string tenantId, QuotaRule rule, decimal cost)
    {
        var period = Periods.Containing(rule.Period, time.GetUtcNow(), rule.AnchorDay);
        if (_entries.TryGetValue((tenantId, rule.MetricKey, period.Start), out var e)) lock (e.Gate) e.Local = Math.Max(0, e.Local - cost);
    }

    public async Task<QuotaSnapshot> GetAsync(string tenantId, QuotaRule rule, CancellationToken ct = default)
    {
        var (entry, period) = await Load(tenantId, rule, ct);
        lock (entry.Gate) return new QuotaSnapshot(rule.MetricKey, rule.Limit, entry.Base + entry.Local, period.End);
    }

    /// <summary>Mesh hook: Tally says this tenant hit the hard limit — stop admitting immediately, whatever the cache says.</summary>
    public void MarkExhausted(UsageThresholdCrossed e)
    {
        if (e.ThresholdName != GateThresholdSource.LimitName) return;
        var entry = _entries.GetOrAdd((e.TenantId, e.MetricKey, e.PeriodStart), _ => new Entry { FetchedAt = time.GetUtcNow() });
        lock (entry.Gate) { entry.Exhausted = true; entry.Base = Math.Max(entry.Base, e.Usage); entry.Local = 0; }
    }

    private async Task<(Entry, UsagePeriod)> Load(string tenantId, QuotaRule rule, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var period = Periods.Containing(rule.Period, now, rule.AnchorDay);
        var entry = _entries.GetOrAdd((tenantId, rule.MetricKey, period.Start), _ => new Entry());
        bool stale;
        lock (entry.Gate) stale = entry.FetchedAt == default || now - entry.FetchedAt >= options.Value.UsageCacheTtl;
        if (stale)
        {
            try
            {
                var fresh = await usage.GetTotalAsync(rule.MetricKey, HourFloor(period.Start), CeilHour(period.End), ct);
                lock (entry.Gate) { entry.Base = Math.Max(fresh, entry.Exhausted ? entry.Base : 0); entry.Local = 0; entry.FetchedAt = now; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not read usage for {Tenant}/{Metric}", tenantId, rule.MetricKey);
                if (!options.Value.FailOpen) throw;
                lock (entry.Gate) entry.FetchedAt = now; // back off: don't hammer a failing Tally on every request
            }
        }
        return (entry, period);
    }

    private static DateTimeOffset HourFloor(DateTimeOffset t) => Periods.Containing(PeriodKind.Hourly, t).Start;
    private static DateTimeOffset CeilHour(DateTimeOffset t) => HourFloor(t) == t ? t : HourFloor(t).AddHours(1);
}

/// <summary>Subscribes the tracker to Tally's threshold events.</summary>
internal sealed class QuotaEventSubscriber(IEventBus bus, QuotaTracker tracker) : Microsoft.Extensions.Hosting.IHostedService
{
    private IDisposable? _subscription;
    public Task StartAsync(CancellationToken ct) { _subscription = bus.Subscribe<UsageThresholdCrossed>((e, _, _) => { tracker.MarkExhausted(e); return Task.CompletedTask; }); return Task.CompletedTask; }
    public Task StopAsync(CancellationToken ct) { _subscription?.Dispose(); return Task.CompletedTask; }
}
