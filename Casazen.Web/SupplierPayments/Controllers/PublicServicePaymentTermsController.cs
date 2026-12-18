using Casazen.Core.Options;
using Casazen.Web.Infrastructure;
using Casazen.Web.SupplierPayments.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Casazen.Web.SupplierPayments.Controllers;

// The times of a job paid through CasaZen are configuration, not constants: the pages read them here instead of writing their own numbers.
[ApiController]
[Route("api/public/service-payment-terms")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.PublicRead)]
public sealed class PublicServicePaymentTermsController(IOptions<SupplierPaymentsOptions> options) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(ServicePaymentTermsDto), StatusCodes.Status200OK)]
    public ActionResult<ServicePaymentTermsDto> Get()
    {
        var terms = options.Value;
        Response.Headers.CacheControl = "public, max-age=300";
        return Ok(new ServicePaymentTermsDto
        {
            AuthorizationValidityHours = terms.AuthorizationValidityHours,
            GuaranteeWindowHours = terms.GuaranteeWindowHours,
            DisputeSupplierReplyHours = terms.DisputeSupplierReplyHours,
            DisputeAiReviewHours = terms.DisputeAiReviewHours,
            DisputeDecisionTargetHours = terms.DisputeDecisionTargetHours,
            DisputeCloseHours = terms.DisputeCloseHours,
        });
    }
}
