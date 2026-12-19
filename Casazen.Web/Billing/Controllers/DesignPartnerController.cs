using Casazen.Core.Billing.Contracts;
using Casazen.Core.Billing.Services;
using Casazen.Core.Features;
using Casazen.Web.Billing.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Casazen.Web.Billing.Controllers;

[ApiController]
[Authorize]
[FeatureGate(FeatureFlags.DesignPartnerProgram)]
[Route("api/billing/design-partner")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(1024)]
public sealed class DesignPartnerController(IDesignPartnerCodes codes, ILogger<DesignPartnerController> logger) : ControllerBase
{
    [HttpPost("check")]
    [EnableRateLimiting(RateLimitPolicies.DesignPartnerCodeCheck)]
    public async Task<IActionResult> Check(DesignPartnerCheckRequest request, CancellationToken ct)
    {
        try
        {
            return await codes.FindAsync(request.Code, ct) is { } code
                ? Ok(DesignPartnerCodeDto.From(code))
                : this.ApiProblem(StatusCodes.Status422UnprocessableEntity, DesignPartner.InvalidCode, "DesignPartnerCodeInvalid");
        }
        catch (Stripe.StripeException ex)
        {
            logger.LogError(ex, "Stripe refused the check of a Design Partner code");
            return this.ApiProblem(StatusCodes.Status503ServiceUnavailable, "subscription_payments_unavailable", "SubscriptionPaymentsUnavailable");
        }
    }
}
