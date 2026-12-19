using Casazen.Web.Authorization;
using Casazen.Web.Billing.DTOs;
using Casazen.Web.DTOs.Billing;
using Casazen.Web.Extensions;
using Casazen.Web.Platform.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Infrastructure;

// One counter per person for every request that carries a Design Partner code, the check and the checkout alike: each asks Stripe
// whether the code exists, so a shared limit is what keeps the codes from being guessed. A checkout without a code is not counted.
public sealed class DesignPartnerCodeRateLimiter(IConfiguration configuration) : PerEmailRateLimiter(Policy, configuration)
{
    public static RateLimitPolicyDefinition Policy { get; } = new("DesignPartnerCode", 10, TimeSpan.FromMinutes(10));
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class DesignPartnerCodeRateLimitAttribute() : TypeFilterAttribute(typeof(DesignPartnerCodeRateLimitFilter));

public sealed class DesignPartnerCodeRateLimitFilter(
    DesignPartnerCodeRateLimiter limiter,
    ILogger<DesignPartnerCodeRateLimitFilter> logger) : PartitionRateLimitFilter(limiter, logger)
{
    protected override (string? Scope, string Key)? Partition(ActionExecutingContext context)
    {
        var code = context.ActionArguments.Values.Select(argument => argument switch
        {
            DesignPartnerCheckRequest check => check.Code,
            CreateCheckoutSessionRequest checkout => checkout.CommercialSignup?.PartnerCode,
            _ => null,
        }).FirstOrDefault(value => value is not null);
        return code is null || context.HttpContext.User.GetUserId() is not { Length: > 0 } user ? null : ("design-partner", user);
    }
}
