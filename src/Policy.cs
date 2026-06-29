using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Tally;

namespace Gate;

internal sealed class DefaultPlanResolver(IOptions<GateOptions> options) : IGatePlanResolver
{
    public Task<string> GetPlanAsync(string tenantId, CancellationToken ct = default) => Task.FromResult(options.Value.DefaultPlan);
}

internal sealed class ConfiguredPolicyProvider(IGatePlanResolver plans, IOptions<GateOptions> options) : IGatePolicyProvider
{
    public async Task<GatePolicy> GetPolicyAsync(string tenantId, CancellationToken ct = default)
    {
        var o = options.Value;
        var plan = await plans.GetPlanAsync(tenantId, ct);
        if (o.Plans.TryGetValue(plan, out var p)) return p;
        return o.Plans.TryGetValue(o.DefaultPlan, out var d) ? d : throw new InvalidOperationException($"Gate has no plan named '{plan}' and no '{o.DefaultPlan}' fallback.");
    }
}

/// <summary>Caches resolved policies briefly so the hot path never waits on the policy hook.</summary>
internal sealed class PolicyCache(IGatePolicyProvider provider, IOptions<GateOptions> options, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, (GatePolicy Policy, DateTimeOffset At)> _cache = new(StringComparer.Ordinal);

    public async Task<GatePolicy> GetAsync(string tenantId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_cache.TryGetValue(tenantId, out var hit) && now - hit.At < options.Value.PolicyCacheTtl) return hit.Policy;
        var policy = await provider.GetPolicyAsync(tenantId, ct);
        _cache[tenantId] = (policy, now);
        return policy;
    }
}

/// <summary>Turns each plan's quotas into Tally thresholds, so Tally announces (on Mesh) when a tenant hits a warning level or its limit.</summary>
internal sealed class GateThresholdSource(PolicyCache policies) : IUsageThresholdSource
{
    public const string LimitName = "gate-limit";
    public const string WarnName = "gate-warn";

    public async Task<IReadOnlyList<UsageThreshold>> GetThresholdsAsync(string tenantId, string metricKey, CancellationToken ct = default)
    {
        var policy = await policies.GetAsync(tenantId, ct);
        var result = new List<UsageThreshold>();
        foreach (var q in policy.Quotas.Where(q => q.MetricKey == metricKey))
        {
            if (q.WarnFraction > 0 && q.WarnFraction < 1) result.Add(new UsageThreshold(WarnName, q.Period, q.Limit * q.WarnFraction, q.AnchorDay));
            result.Add(new UsageThreshold(LimitName, q.Period, q.Limit, q.AnchorDay));
        }
        return result;
    }
}
