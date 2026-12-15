using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/payments/{id:guid}/recovery")]
[Authorize(Policy = CasazenPolicies.PaymentWrite)]
public sealed class PaymentRecoveryController(
    PaymentRecoveryService recovery, IHostResourceLookup hostResources, IAuthorizationService authorization, IFeatureFlags features) : ControllerBase
{
    private async Task<Guid?> AuthorizedBookingAsync(Guid id, CancellationToken ct)
    {
        if (!features.IsEnabled(FeatureFlags.PaymentRecovery)) return null;
        if (await recovery.BookingIdAsync(id, ct) is not { } bookingId) return null;
        var resource = await hostResources.ForBookingAsync(bookingId, ct);
        return resource != null && await authorization.IsAuthorizedAsync(User, resource, PaymentOperations.Write) ? bookingId : null;
    }

    [HttpGet]
    public async Task<ActionResult<PaymentRecoveryOptions>> Get(Guid id, CancellationToken ct)
    {
        if (await AuthorizedBookingAsync(id, ct) is not { } bookingId) return NotFound();
        return Ok(await recovery.OptionsAsync(bookingId, id, ct));
    }

    [HttpPost("reminder")]
    public Task<ActionResult<PaymentRecoveryResult>> Remind(Guid id, PaymentRecoveryRequest request, CancellationToken ct) =>
        Execute(id, request, false, ct);

    [HttpPost("charge")]
    public Task<ActionResult<PaymentRecoveryResult>> Charge(Guid id, PaymentRecoveryRequest request, CancellationToken ct) =>
        Execute(id, request, true, ct);

    private async Task<ActionResult<PaymentRecoveryResult>> Execute(Guid id, PaymentRecoveryRequest request, bool charge, CancellationToken ct)
    {
        if (await AuthorizedBookingAsync(id, ct) is not { } bookingId) return NotFound();
        return Ok(await recovery.ExecuteAsync(bookingId, id, charge, request, ct));
    }
}
