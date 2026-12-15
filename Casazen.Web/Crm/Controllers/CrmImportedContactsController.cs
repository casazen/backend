using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The confirmation e-mail asked for the imported lists at once (<see cref="ImportedContactConfirmationService"/>). The same policy as the
/// import itself, and the caller's scope: a host limited to some properties asks only for the addresses imported for them.
/// </summary>
[ApiController]
[Route("api/crm/contacts/imported")]
[FeatureGate(FeatureFlags.CrmMarketing)]
[FeatureGate(FeatureFlags.MarketingImportConfirmation)]
[Authorize(Policy = CasazenPolicies.Marketing)]
public sealed class CrmImportedContactsController(
    ImportedContactConfirmationService confirmations,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ControllerBase
{
    [HttpPost("send-confirmations")]
    [ProducesResponseType(typeof(ImportedConfirmationsResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SendConfirmations([FromBody] SendImportedConfirmationsRequest? request, CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return Forbid();

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
        if (scope is null)
            return Forbid();

        var result = await confirmations.RequestAsync(scope, request?.PropertyId, cancellationToken);
        return Accepted(new ImportedConfirmationsResponse(result.Queued, result.Remaining));
    }

    public sealed record SendImportedConfirmationsRequest(Guid? PropertyId);

    public sealed record ImportedConfirmationsResponse(int Queued, int Remaining);
}
