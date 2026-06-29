using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Bedrock;
using Tally;

namespace Gate;

internal static class GateItems
{
    public const string Context = "gate";
}

internal sealed record GateRequestContext(string? TenantId, GatePolicy? Policy, bool Exempt);

/// <summary>Resolves who the caller is and which policy applies, so the (synchronous) partitioned limiter can read it from <c>HttpContext.Items</c>.</summary>
internal sealed class GatePolicyMiddleware(RequestDelegate next, PolicyCache policies, IOptions<GateOptions> options, ILogger<GatePolicyMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext http, ITenantContext tenant)
    {
        var o = options.Value;
        var endpoint = http.GetEndpoint();
        var exempt = endpoint?.Metadata.GetMetadata<GateExemptAttribute>() is not null
            || o.ExemptPaths.Any(p => http.Request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));

        GatePolicy? policy = null;
        var tenantId = tenant.TenantId;
        if (!exempt && tenantId is not null)
        {
            try { policy = await policies.GetAsync(tenantId, http.RequestAborted); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Gate policy lookup failed for tenant {Tenant}", tenantId);
                if (!o.FailOpen) { await Problem(http, StatusCodes.Status503ServiceUnavailable, "gate-unavailable", "Service unavailable", "The request could not be checked against your plan."); return; }
                exempt = true;
            }
        }
        http.Items[GateItems.Context] = new GateRequestContext(tenantId, policy, exempt);
        await next(http);
    }

    internal static Task Problem(HttpContext http, int status, string type, string title, string detail, IDictionary<string, object?>? extensions = null)
    {
        http.Response.StatusCode = status;
        var problem = new ProblemDetails { Status = status, Type = type, Title = title, Detail = detail };
        if (extensions is not null) foreach (var (k, v) in extensions) problem.Extensions[k] = v;
        return http.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
    }
}

/// <summary>Meters endpoints marked with <see cref="QuotaAttribute"/> against the tenant's plan quota, after the rate limiter has admitted the request.</summary>
internal sealed class GateQuotaMiddleware(RequestDelegate next, IQuotaTracker quotas, IUsageRecorder recorder, TimeProvider time, ILogger<GateQuotaMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext http)
    {
        if (http.Items[GateItems.Context] is not GateRequestContext { Exempt: false, TenantId: { } tenantId, Policy: { } policy }
            || (http.GetEndpoint()?.Metadata.GetOrderedMetadata<QuotaAttribute>() ?? []) is not { Count: > 0 } metered)
        {
            await next(http);
            return;
        }

        var reserved = new List<(QuotaRule Rule, decimal Cost)>();
        foreach (var m in metered)
        {
            var rule = policy.Quotas.FirstOrDefault(q => q.MetricKey == m.MetricKey);
            if (rule is null) continue; // this plan doesn't limit that metric

            QuotaCheck check;
            try { check = await quotas.TryReserveAsync(tenantId, rule, m.Cost, http.RequestAborted); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Quota check failed for {Tenant}/{Metric}", tenantId, m.MetricKey);
                foreach (var r in reserved) quotas.Release(tenantId, r.Rule, r.Cost);
                await GatePolicyMiddleware.Problem(http, StatusCodes.Status503ServiceUnavailable, "gate-unavailable", "Service unavailable", "Your usage could not be verified right now.");
                return;
            }

            AddHeaders(http, check.Snapshot);
            if (check.Decision == QuotaDecision.Exceeded)
            {
                foreach (var r in reserved) quotas.Release(tenantId, r.Rule, r.Cost);
                var retry = Math.Max(1, (int)Math.Ceiling((check.Snapshot.PeriodEnd - time.GetUtcNow()).TotalSeconds));
                http.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
                await GatePolicyMiddleware.Problem(http, StatusCodes.Status429TooManyRequests, "quota-exceeded", "Quota exceeded",
                    $"Your plan '{policy.Plan}' allows {rule.Limit:0.##} {rule.MetricKey} per {rule.Period.ToString().ToLowerInvariant()} period; {check.Snapshot.Used - m.Cost:0.##} already used.",
                    new Dictionary<string, object?> { ["metric"] = rule.MetricKey, ["limit"] = rule.Limit, ["resetAt"] = check.Snapshot.PeriodEnd });
                return;
            }
            reserved.Add((rule, m.Cost));
        }

        await next(http);

        var ok = http.Response.StatusCode < 400;
        foreach (var (rule, cost) in reserved)
        {
            if (!ok) { quotas.Release(tenantId, rule, cost); continue; } // failed requests aren't billed
            try { await recorder.RecordUsageAsync(tenantId, rule.MetricKey, cost, idempotencyKey: null, cancellationToken: CancellationToken.None); }
            catch (Exception ex) { logger.LogError(ex, "Could not record {Metric} usage for {Tenant}", rule.MetricKey, tenantId); }
        }
    }

    private static void AddHeaders(HttpContext http, QuotaSnapshot s)
    {
        http.Response.Headers[$"X-Quota-Limit"] = s.Limit.ToString("0.##", CultureInfo.InvariantCulture);
        http.Response.Headers[$"X-Quota-Remaining"] = s.Remaining.ToString("0.##", CultureInfo.InvariantCulture);
        http.Response.Headers[$"X-Quota-Reset"] = s.PeriodEnd.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        http.Response.Headers[$"X-Quota-Metric"] = s.MetricKey;
    }
}

public static class GateExtensions
{
    /// <summary>Meter this endpoint against a quota metric (default cost 1 unit per successful request).</summary>
    public static TBuilder WithQuota<TBuilder>(this TBuilder builder, string metricKey, double cost = 1) where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new QuotaAttribute(metricKey, cost));

    /// <summary>Exempt this endpoint from rate limits and quotas.</summary>
    public static TBuilder DisableGate<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new GateExemptAttribute());

    /// <summary>
    /// Adds Gate: policy resolution → ASP.NET Core rate limiter → quota metering. Place after authentication and Passport's <c>UsePassportTenant()</c>
    /// (so the tenant is known) and after <c>UseRouting()</c> (so endpoint metadata is available).
    /// </summary>
    public static IApplicationBuilder UseGate(this IApplicationBuilder app)
    {
        app.UseMiddleware<GatePolicyMiddleware>();
        app.UseRateLimiter();
        return app.UseMiddleware<GateQuotaMiddleware>();
    }

    internal static PartitionedRateLimiter<HttpContext> CreateGlobalLimiter(GateOptions options)
        => PartitionedRateLimiter.Create<HttpContext, string>(http =>
        {
            if (http.Items[GateItems.Context] is not GateRequestContext ctx || ctx.Exempt) return RateLimitPartition.GetNoLimiter("exempt");

            RateLimitRule? rule;
            string key;
            if (ctx.TenantId is null) { rule = options.AnonymousRate; key = "anon:" + (http.Connection.RemoteIpAddress ?? IPAddress.None); }
            else { rule = ctx.Policy?.Rate; key = $"tenant:{ctx.TenantId}:{ctx.Policy?.Plan}:{rule?.Permits}/{rule?.Window.Ticks}/{rule?.BucketSize}"; } // a plan change starts a fresh bucket
            if (rule is null) return RateLimitPartition.GetNoLimiter(key);

            return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = rule.BucketSize, TokensPerPeriod = rule.Permits, ReplenishmentPeriod = rule.Window, AutoReplenishment = true,
                QueueLimit = 0, QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            });
        });
}
