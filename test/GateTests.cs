using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Bedrock;
using Mesh;
using Tally;
using Tally.Data;

namespace Gate.Tests;

public sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class InMemoryTallyDb(InMemoryDatabaseRoot root, string name, ITenantContext ambient) : ITallyDbFactory
{
    private TallyDb Make(ITenantContext t) => new(new DbContextOptionsBuilder<TallyDb>().UseInMemoryDatabase(name, root).AddInterceptors(new TenantSaveChangesInterceptor(t)).Options, t);
    public TallyDb CreateTenant() => Make(ambient);
    public TallyDb CreateSystem() => Make(FixedTenantContext.System);
}

public sealed class MapPlans(Dictionary<string, string> map) : IGatePlanResolver
{
    public Task<string> GetPlanAsync(string tenantId, CancellationToken ct = default) => Task.FromResult(map.GetValueOrDefault(tenantId, "free"));
}

public sealed class BrokenPolicies : IGatePolicyProvider
{
    public Task<GatePolicy> GetPolicyAsync(string tenantId, CancellationToken ct = default) => throw new InvalidOperationException("plan service down");
}

public sealed class Site : IAsyncDisposable
{
    public static readonly DateTimeOffset T0 = new(2026, 3, 15, 10, 30, 0, TimeSpan.Zero);
    public FakeTime Time { get; } = new(T0);
    public Dictionary<string, string> PlanOf { get; } = [];
    public WebApplication App { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;
    public IUsageRecorder Recorder => App.Services.GetRequiredService<IUsageRecorder>();
    public IUsageQuery Query => App.Services.GetRequiredService<IUsageQuery>();
    public ITenantContextAccessor Tenants => App.Services.GetRequiredService<ITenantContextAccessor>();
    public List<UsageThresholdCrossed> Crossed { get; } = [];
    public int Calls;

    public static GatePolicy Free(int burst = 3, params QuotaRule[] quotas) => new("free", new RateLimitRule(burst, TimeSpan.FromMinutes(1)), quotas);

    public static async Task<Site> StartAsync(Action<GateOptions>? configure = null, Action<IServiceCollection>? more = null, bool withPlans = true)
    {
        var site = new Site();
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseTestServer();
        b.Logging.ClearProviders();
        var s = b.Services;
        s.AddSingleton<TimeProvider>(site.Time);
        var ambient = new AmbientTenantContext();
        s.AddSingleton(ambient); s.AddSingleton<ITenantContextAccessor>(ambient); s.AddSingleton<ITenantContext>(ambient);
        s.AddSingleton<ITallyDbFactory>(new InMemoryTallyDb(new InMemoryDatabaseRoot(), Guid.NewGuid().ToString(), ambient));
        s.AddMesh();
        s.AddTally(o => o.Synchronous = true);
        if (withPlans) s.AddSingleton<IGatePlanResolver>(new MapPlans(site.PlanOf));
        s.AddGate(o =>
        {
            o.Plans["free"] = Free(3, new QuotaRule("api.calls", 5));
            o.Plans["pro"] = new GatePolicy("pro", new RateLimitRule(1000, TimeSpan.FromMinutes(1)), [new QuotaRule("api.calls", 1000)]);
            o.Plans["unlimited"] = GatePolicy.Unlimited();
            o.DefaultPlan = "free";
            o.UsageCacheTtl = TimeSpan.Zero;         // always re-read Tally unless a test says otherwise
            o.PolicyCacheTtl = TimeSpan.FromMinutes(1);
            configure?.Invoke(o);
        });
        more?.Invoke(s);

        var app = b.Build();
        // stand-in for Passport's UsePassportTenant(): the tenant comes from a header
        app.Use(async (ctx, next) =>
        {
            var t = ctx.Request.Headers["X-Tenant"].ToString();
            if (t.Length > 0) { using (ambient.Use(t)) await next(); } else await next();
        });
        app.UseRouting();
        app.UseGate();
        app.MapGet("/plain", () => { Interlocked.Increment(ref site.Calls); return "ok"; });
        app.MapGet("/metered", () => { Interlocked.Increment(ref site.Calls); return "ok"; }).WithQuota("api.calls");
        app.MapGet("/expensive", () => "ok").WithQuota("api.calls", 3);
        app.MapGet("/flaky", () => Results.StatusCode(500)).WithQuota("api.calls");
        app.MapGet("/exempt", () => "ok").DisableGate();
        app.MapGet("/health", () => "healthy");
        await app.StartAsync();
        site.App = app;
        site.Client = app.GetTestClient();
        app.Services.GetRequiredService<IEventBus>().Subscribe<UsageThresholdCrossed>((e, _, _) => { lock (site.Crossed) site.Crossed.Add(e); return Task.CompletedTask; });
        return site;
    }

    public async Task<HttpResponseMessage> Get(string path, string? tenant = "acme")
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (tenant is not null) req.Headers.Add("X-Tenant", tenant);
        return await Client.SendAsync(req);
    }

    public async Task<decimal> Used(string tenant, string metric = "api.calls")
    {
        using var _ = Tenants.Use(tenant);
        return await Query.GetCurrentPeriodUsageAsync(metric);
    }

    public async ValueTask DisposeAsync() => await App.DisposeAsync();
}

public class RateLimitTests
{
    [Fact]
    public async Task Requests_beyond_the_plans_burst_get_429_with_problem_details_and_retry_after()
    {
        await using var site = await Site.StartAsync();
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain")).StatusCode);

        var res = await site.Get("/plain");
        Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
        Assert.Equal("application/problem+json", res.Content.Headers.ContentType!.MediaType);
        Assert.NotNull(res.Headers.RetryAfter);
        var problem = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("rate-limited", problem.GetProperty("type").GetString());
        Assert.Equal(3, site.Calls); // the handler never ran for the rejected request
    }

    [Fact]
    public async Task Tenants_have_separate_buckets_and_plans_have_separate_limits()
    {
        await using var site = await Site.StartAsync();
        site.PlanOf["big"] = "pro";
        for (var i = 0; i < 3; i++) await site.Get("/plain", "small");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/plain", "small")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain", "other-small")).StatusCode);   // different tenant, own bucket
        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain", "big")).StatusCode);   // pro plan: far higher
    }

    [Fact]
    public async Task Tokens_replenish_over_time()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", new RateLimitRule(1, TimeSpan.FromMilliseconds(200)), []));
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/plain")).StatusCode);
        await Task.Delay(300);
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain")).StatusCode);
    }

    [Fact]
    public async Task Anonymous_callers_share_the_anonymous_limit_and_exempt_routes_are_never_limited()
    {
        await using var site = await Site.StartAsync(o => o.AnonymousRate = new RateLimitRule(2, TimeSpan.FromMinutes(1)));
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain", null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/plain", null)).StatusCode);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await site.Get("/health", null)).StatusCode);   // exempt path
            Assert.Equal(HttpStatusCode.OK, (await site.Get("/exempt", null)).StatusCode);   // exempt endpoint
            Assert.Equal(HttpStatusCode.OK, (await site.Get("/exempt", "acme")).StatusCode);
        }
    }

    [Fact]
    public async Task Plans_without_a_rate_rule_are_unlimited()
    {
        await using var site = await Site.StartAsync();
        site.PlanOf["vip"] = "unlimited";
        for (var i = 0; i < 50; i++) Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain", "vip")).StatusCode);
    }

    [Fact]
    public async Task Plan_changes_take_effect_after_the_policy_cache_expires()
    {
        await using var site = await Site.StartAsync();
        for (var i = 0; i < 3; i++) await site.Get("/plain");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/plain")).StatusCode);

        site.PlanOf["acme"] = "pro";                                          // upgraded…
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/plain")).StatusCode);   // …but the policy is cached
        site.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain")).StatusCode);                // now on pro's fresh bucket
    }
}

public class QuotaTests
{
    [Fact]
    public async Task Quota_allows_up_to_the_limit_records_usage_in_tally_then_returns_429()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 5)]));
        for (var i = 1; i <= 5; i++)
        {
            var ok = await site.Get("/metered");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal((5 - i).ToString(), ok.Headers.GetValues("X-Quota-Remaining").Single());
        }

        var res = await site.Get("/metered");
        Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
        var problem = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("quota-exceeded", problem.GetProperty("type").GetString());
        Assert.Equal("api.calls", problem.GetProperty("metric").GetString());
        Assert.Equal(5, problem.GetProperty("limit").GetDecimal());
        Assert.Equal(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero), problem.GetProperty("resetAt").GetDateTimeOffset());
        Assert.True(res.Headers.RetryAfter!.Delta > TimeSpan.FromDays(1));            // until the period resets
        Assert.Equal(5, site.Calls);
        Assert.Equal(5, await site.Used("acme"));                                    // exactly the admitted requests were billed
    }

    [Fact]
    public async Task Quotas_are_per_tenant_and_only_apply_to_metered_endpoints()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 2)]));
        for (var i = 0; i < 2; i++) await site.Get("/metered", "acme");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/metered", "acme")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered", "globex")).StatusCode);       // other tenant, own quota
        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.OK, (await site.Get("/plain", "acme")).StatusCode); // unmetered endpoint
        Assert.Equal(0, await site.Used("globex", "other.metric"));
    }

    [Fact]
    public async Task Endpoint_cost_is_charged_and_must_fit()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 7)]));
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/expensive")).StatusCode);   // 3
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/expensive")).StatusCode);   // 6
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/expensive")).StatusCode);   // 9 > 7
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered")).StatusCode);      // 1 still fits (7)
        Assert.Equal(7, await site.Used("acme"));
    }

    [Fact]
    public async Task Failed_requests_are_not_billed_and_free_up_their_reservation()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 2)]));
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.InternalServerError, (await site.Get("/flaky")).StatusCode);
        Assert.Equal(0, await site.Used("acme"));
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered")).StatusCode);       // quota untouched by the failures
    }

    [Fact]
    public async Task Usage_recorded_elsewhere_counts_once_the_cache_refreshes()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 5)]));
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered")).StatusCode);
        await site.Recorder.RecordUsageAsync("acme", "api.calls", 10);                    // e.g. another service instance metered a big batch job
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/metered")).StatusCode);   // UsageCacheTtl = 0 ⇒ re-read from Tally
    }

    [Fact]
    public async Task Tally_threshold_events_block_a_tenant_immediately_even_with_a_long_usage_cache()
    {
        await using var site = await Site.StartAsync(o =>
        {
            o.UsageCacheTtl = TimeSpan.FromHours(1);
            o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 5)]);
        });
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered")).StatusCode);          // cache now holds "1 used"

        await site.Recorder.RecordUsageAsync("acme", "api.calls", 10);                      // outside Gate: crosses the plan limit; Tally publishes on Mesh

        Assert.Contains(site.Crossed, c => (c.ThresholdName, c.TenantId, c.Limit) == ("gate-limit", "acme", 5m));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/metered")).StatusCode);   // no waiting for the cache to expire
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered", "globex")).StatusCode);      // other tenants unaffected
    }

    [Fact]
    public async Task Soft_quotas_never_block_but_still_report_and_raise_events()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 2, Soft: true)]));
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered")).StatusCode);
        var last = await site.Get("/metered");
        Assert.Equal("0", last.Headers.GetValues("X-Quota-Remaining").Single());
        Assert.Contains(site.Crossed, c => c.ThresholdName == "gate-limit");              // alerting/billing still hear about it
        Assert.Equal(5, await site.Used("acme"));
    }

    [Fact]
    public async Task Plan_quotas_become_tally_thresholds_with_a_warning_level()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 10, WarnFraction: 0.8m), new QuotaRule("storage.gb", 100, PeriodKind.Daily, WarnFraction: 0)]));
        var source = site.App.Services.GetRequiredService<IUsageThresholdSource>();
        var api = await source.GetThresholdsAsync("acme", "api.calls");
        Assert.Equal([("gate-warn", 8m), ("gate-limit", 10m)], api.Select(t => (t.Name, t.Limit)));
        Assert.Equal([("gate-limit", PeriodKind.Daily)], (await source.GetThresholdsAsync("acme", "storage.gb")).Select(t => (t.Name, t.Period)));
        Assert.Empty(await source.GetThresholdsAsync("acme", "unrelated"));

        for (var i = 0; i < 8; i++) await site.Get("/metered");
        Assert.Contains(site.Crossed, c => c.ThresholdName == "gate-warn" && c.Usage == 8);
        Assert.DoesNotContain(site.Crossed, c => c.ThresholdName == "gate-limit");
    }

    [Fact]
    public async Task Quota_period_resets_with_the_billing_window()
    {
        await using var site = await Site.StartAsync(o => o.Plans["free"] = new GatePolicy("free", null, [new QuotaRule("api.calls", 1)]));
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/metered")).StatusCode);
        site.Time.Now = new DateTimeOffset(2026, 4, 2, 0, 0, 0, TimeSpan.Zero);                // next month
        site.Time.Advance(TimeSpan.Zero);
        Assert.Equal(HttpStatusCode.OK, (await site.Get("/metered")).StatusCode);
    }
}

public class ResilienceTests
{
    [Fact]
    public async Task When_the_policy_source_is_down_gate_fails_open_or_closed_as_configured()
    {
        await using var open = await Site.StartAsync(more: s => s.AddSingleton<IGatePolicyProvider, BrokenPolicies>());
        Assert.Equal(HttpStatusCode.OK, (await open.Get("/metered")).StatusCode);

        await using var closed = await Site.StartAsync(o => o.FailOpen = false, s => s.AddSingleton<IGatePolicyProvider, BrokenPolicies>());
        var res = await closed.Get("/metered");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal("gate-unavailable", JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString());
    }

    private sealed class BrokenUsage : IUsageQuery
    {
        public Task<decimal> GetTotalAsync(string metricKey, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => throw new InvalidOperationException("tally down");
        public Task<decimal> GetCurrentPeriodUsageAsync(string metricKey, PeriodKind period = PeriodKind.Monthly, int anchorDay = 1, DateTimeOffset? at = null, CancellationToken ct = default) => throw new InvalidOperationException("tally down");
        public Task<IReadOnlyList<UsagePoint>> GetSeriesAsync(string metricKey, DateTimeOffset from, DateTimeOffset to, Granularity granularity = Granularity.Day, CancellationToken ct = default) => throw new InvalidOperationException("tally down");
        public Task<IReadOnlyList<string>> ListMetricsAsync(CancellationToken ct = default) => throw new InvalidOperationException("tally down");
    }

    [Fact]
    public async Task When_tally_is_unreadable_metered_requests_follow_the_fail_open_setting()
    {
        void Break(IServiceCollection s) { s.RemoveAll<IUsageQuery>(); s.AddSingleton<IUsageQuery, BrokenUsage>(); }
        await using var open = await Site.StartAsync(more: Break);
        Assert.Equal(HttpStatusCode.OK, (await open.Get("/metered")).StatusCode);

        await using var closed = await Site.StartAsync(o => o.FailOpen = false, Break);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await closed.Get("/metered")).StatusCode);
    }

    [Fact]
    public async Task Default_plan_resolver_uses_the_default_plan_for_everyone()
    {
        await using var site = await Site.StartAsync(withPlans: false, configure: o => o.DefaultPlan = "free");
        for (var i = 0; i < 3; i++) await site.Get("/plain", "any");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await site.Get("/plain", "any")).StatusCode);
    }
}
