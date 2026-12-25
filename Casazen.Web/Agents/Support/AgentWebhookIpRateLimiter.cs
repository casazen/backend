using Casazen.Web.Extensions;
using Casazen.Web.Infrastructure;
using Casazen.Web.Platform.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Agents.Support;

// The policy of the endpoint counts each address apart: whoever tries one address after the other meets this one.
public sealed class AgentWebhookIpRateLimiter(IConfiguration configuration) : PerEmailRateLimiter(Policy, configuration)
{
    public static RateLimitPolicyDefinition Policy { get; } = new("AgentWebhookPerIp", 300, TimeSpan.FromMinutes(1));
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class AgentWebhookIpRateLimitAttribute() : TypeFilterAttribute(typeof(AgentWebhookIpRateLimitFilter));

public sealed class AgentWebhookIpRateLimitFilter(AgentWebhookIpRateLimiter limiter, ILogger<AgentWebhookIpRateLimitFilter> logger) : PartitionRateLimitFilter(limiter, logger)
{
    protected override (string? Scope, string Key)? Partition(ActionExecutingContext context) => (null, ClientIp.GetRateLimitKey(context.HttpContext));
}
