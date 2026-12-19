using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Infrastructure;
using Casazen.Web.Payments.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Payments.Controllers;

[ApiController]
[Route("api/payments/{id:guid}/void")]
[Authorize(Policy = CasazenPolicies.PaymentWrite)]
[FeatureGate(FeatureFlags.BookingWorkspace)]
[PrivateAnswer]
public sealed class PaymentVoidController(
    IPaymentService payments,
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IManualPaymentService manualPayments) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType(typeof(VoidedPaymentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Void(
        Guid id,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] VoidPaymentRequest? request,
        CancellationToken ct)
    {
        if (User.GetUserId() is not { Length: > 0 } userId)
            return Unauthorized();

        var payment = await payments.GetPaymentAsync(id);
        if (payment is null)
            return PaymentNotFound();

        var check = await this.BookingAsync(resources, authorization, payment.BookingId, PaymentOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        if (check.Resource!.OrgId != payment.OrgId)
            return PaymentNotFound();

        var voided = await manualPayments.VoidAsync(
            new ManualPaymentVoidCommand(check.Resource.OrgId, id, userId, request?.Reason), ct);
        return Ok(VoidedPaymentDto.From(voided));
    }

    private ObjectResult PaymentNotFound() => this.ApiProblem(StatusCodes.Status404NotFound, "payment_not_found", "PaymentNotFound");
}
