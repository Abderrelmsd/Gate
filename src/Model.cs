using Tally;

namespace Gate;

/// <summary>Token-bucket rate limit: <see cref="Permits"/> new requests allowed per <see cref="Window"/>, with up to <see cref="Burst"/> banked.</summary>
public sealed record RateLimitRule(int Permits, TimeSpan Window, int? Burst = null)
{
    public int BucketSize => Math.Max(Burst ?? Permits, Permits);
}

/// <summary>A usage quota on a Tally metric for the tenant's billing period.</summary>
/// <param name="Soft">Soft quotas never block: they only surface headers (and Tally threshold events for alerting/billing).</param>
/// <param name="WarnFraction">Fraction of the limit at which a warning threshold event is emitted (0 disables).</param>
public sealed record QuotaRule(string MetricKey, decimal Limit, PeriodKind Period = PeriodKind.Monthly, int AnchorDay = 1, bool Soft = false, decimal WarnFraction = 0.8m);

/// <summary>What a plan allows. Products define tiers (free/pro/enterprise…) and how tenants map to them.</summary>
public sealed record GatePolicy(string Plan, RateLimitRule? Rate, IReadOnlyList<QuotaRule> Quotas)
{
    public static GatePolicy Unlimited(string plan = "unlimited") => new(plan, null, []);
}

public sealed class GateOptions
{
    public const string SectionName = "Gate";

    public string DefaultPlan { get; set; } = "default";

    /// <summary>Plans by name. The policy hook (<see cref="IGatePolicyProvider"/>) can replace this entirely.</summary>
    public Dictionary<string, GatePolicy> Plans { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["default"] = new("default", new RateLimitRule(100, TimeSpan.FromMinutes(1)), []),
    };

    /// <summary>Applied to requests without a tenant (per client IP).</summary>
    public RateLimitRule AnonymousRate { get; set; } = new(30, TimeSpan.FromMinutes(1));

    /// <summary>How long a tenant's resolved policy is cached (plan changes take effect after this).</summary>
    public TimeSpan PolicyCacheTtl { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a usage figure read from Tally is trusted before re-reading. Local admissions are added immediately in between.</summary>
    public TimeSpan UsageCacheTtl { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>If Tally/the policy source is unavailable: allow the request (true, favours availability) or reject it (false).</summary>
    public bool FailOpen { get; set; } = true;

    /// <summary>Paths that are never limited (health checks, metrics).</summary>
    public List<string> ExemptPaths { get; set; } = ["/health", "/healthz", "/ready"];
}

/// <summary>Product hook: which plan is this tenant on? (e.g. from Passport tenant config or your billing system.)</summary>
public interface IGatePlanResolver
{
    Task<string> GetPlanAsync(string tenantId, CancellationToken cancellationToken = default);
}

/// <summary>Product hook: the full policy (rate + quotas) for a tenant. The default combines <see cref="IGatePlanResolver"/> with <see cref="GateOptions.Plans"/>.</summary>
public interface IGatePolicyProvider
{
    Task<GatePolicy> GetPolicyAsync(string tenantId, CancellationToken cancellationToken = default);
}

/// <summary>Marks an endpoint as consuming <see cref="Cost"/> units of a metered quota.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class QuotaAttribute(string metricKey, double cost = 1) : Attribute
{
    public string MetricKey { get; } = metricKey;
    public decimal Cost { get; } = (decimal)cost;
}

/// <summary>Exempts an endpoint from Gate (rate limits and quotas).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class GateExemptAttribute : Attribute;

public sealed record QuotaSnapshot(string MetricKey, decimal Limit, decimal Used, DateTimeOffset PeriodEnd)
{
    public decimal Remaining => Math.Max(0, Limit - Used);
}
