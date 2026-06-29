using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Tally;

namespace Gate;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers Gate on top of ASP.NET Core's rate limiter. Requires Tally (<c>AddTally</c>), Mesh and Bedrock. Gate also installs itself as Tally's
    /// <see cref="IUsageThresholdSource"/> so plan quotas become Tally thresholds. Implement <see cref="IGatePlanResolver"/> / <see cref="IGatePolicyProvider"/> to plug in your tiers.
    /// </summary>
    public static IServiceCollection AddGate(this IServiceCollection services, Action<GateOptions>? configure = null)
    {
        var o = services.AddOptions<GateOptions>();
        if (configure is not null) o.Configure(configure);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IGatePlanResolver, DefaultPlanResolver>();
        services.TryAddSingleton<IGatePolicyProvider, ConfiguredPolicyProvider>();
        services.TryAddSingleton<PolicyCache>();
        services.TryAddSingleton<QuotaTracker>();
        services.TryAddSingleton<IQuotaTracker>(sp => sp.GetRequiredService<QuotaTracker>());
        services.AddHostedService<QuotaEventSubscriber>();

        services.RemoveAll<IUsageThresholdSource>();
        services.AddSingleton<IUsageThresholdSource, GateThresholdSource>();

        services.AddRateLimiter(rl =>
        {
            rl.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            rl.OnRejected = async (ctx, ct) =>
            {
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
                    ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                await GatePolicyMiddleware.Problem(ctx.HttpContext, StatusCodes.Status429TooManyRequests, "rate-limited", "Too many requests", "You have exceeded your plan's request rate; retry after the indicated delay.");
            };
        });
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<GateOptions>>((rl, gate) => rl.GlobalLimiter = GateExtensions.CreateGlobalLimiter(gate.Value));
        return services;
    }
}
