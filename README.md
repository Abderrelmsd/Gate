# Gate

API rate limiting and per-tenant, per-plan quotas for ASP.NET Core. Gate uses the framework's built-in rate limiter and ties quotas to the usage that Tally records.

Use it to stop one tenant from overwhelming your API (rate limits) and to enforce what each plan includes (quotas).

## Install

```bash
dotnet add package abderrelmsd.Gate
```

## Quick start

```csharp
services.AddMesh(); services.AddTally(); services.AddTallyBedrockData();
services.AddGate(o =>
{
    o.Plans["free"] = new GatePolicy("free", new RateLimitRule(60, TimeSpan.FromMinutes(1), Burst: 20), [new QuotaRule("api.calls", 10_000)]);
    o.Plans["pro"]  = new GatePolicy("pro",  new RateLimitRule(1_000, TimeSpan.FromMinutes(1)),        [new QuotaRule("api.calls", 1_000_000)]);
});
services.AddSingleton<IGatePlanResolver, MyBillingPlanResolver>();      // which plan is this tenant on?

app.UseAuthentication(); app.UsePassportTenant(); app.UseRouting();
app.UseGate();                                                            // policy -> rate limiter -> quota metering
app.MapGet("/orders", ...).WithQuota("api.calls");                        // a metered endpoint (cost 1)
app.MapGet("/generate", ...).WithQuota("ai.tokens", 250);                 // a heavier call costs more
app.MapGet("/health", ...).DisableGate();
```

`UseGate()` must run after tenant resolution (`UsePassportTenant`) and after routing, since it reads endpoint metadata.

## Rate limiting

A token bucket per tenant (per plan, per rule), enforced by `Microsoft.AspNetCore.RateLimiting`. A plan change starts a fresh bucket. Anonymous callers share a per-IP limit (`AnonymousRate`). Rejections are RFC 7807 problem documents (`rate-limited`) with a `Retry-After` header.

## Quotas

Quotas compare Tally's usage for the current period against the plan's `QuotaRule`s.
- **Hard** limits reject with `quota-exceeded` (429, `Retry-After` set to the end of the period).
- **Soft** limits never block. They report through `X-Quota-Limit`, `X-Quota-Remaining`, `X-Quota-Reset` and `X-Quota-Metric` headers and Tally events.
- **Only successful requests count.** Usage is recorded to Tally after a response below 400, and a failed request releases its reservation.

Because Tally's total is cached briefly (`UsageCacheTtl`), Gate adds its own admissions locally right away, so bursts cannot overshoot between refreshes. Other instances' traffic can be under-counted for up to the cache lifetime, so enforcement is approximately real-time and exact accounting stays in Tally.

## Fast reaction through Tally

Gate replaces Tally's threshold source: every `QuotaRule` becomes a `gate-warn` threshold (a fraction of the limit) and a `gate-limit` threshold. When Tally publishes `UsageThresholdCrossed` for `gate-limit` on Mesh, the tenant is marked exhausted immediately, so other instances stop admitting without waiting for their caches.

## Policies

Plans come from `GateOptions.Plans`, from your `IGatePlanResolver` (tenant to plan name), or from a full `IGatePolicyProvider`. Policies are cached (`PolicyCacheTtl`) so the hot path never waits on your resolver. A small middleware resolves the policy first and hands it over through `HttpContext.Items`, because the framework's partition functions are synchronous.

## Failure behaviour

If the policy source or Tally cannot be read, requests are **admitted** by default (`FailOpen = true`) and the failure is logged loudly. Set it to `false` to fail closed with a `503` (`gate-unavailable`) problem.

## Exemptions

`DisableGate()` on an endpoint, `[GateExempt]` on a controller, or `ExemptPaths` (default `/health`, `/healthz`, `/ready`).

## Configuration

Section `Gate`.

| Option | Default | Meaning |
|---|---|---|
| `DefaultPlan` | `default` | Plan used when the resolver returns nothing |
| `Plans` | empty | Named `GatePolicy` values |
| `AnonymousRate` | 30 per minute | Limit for unauthenticated callers, per IP |
| `PolicyCacheTtl` | `1 min` | How long a resolved policy is cached |
| `UsageCacheTtl` | `5 s` | How long Tally's usage total is cached |
| `FailOpen` | `true` | Admit requests when policy or usage cannot be read |
| `ExemptPaths` | health paths | Paths that skip Gate |

## Depends on

Tally, Mesh and Bedrock.
