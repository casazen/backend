using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

/// <summary>
/// The CRM contacts of the caller's org: what the host can do with one contact. Today it asks for the double opt-in e-mail of an address
/// that is not confirmed yet. Behind <c>Features:CrmMarketing</c> (404 while it is off, before authentication) and the policy
/// <see cref="CasazenPolicies.GuestWrite"/>. The caller acts only on a contact the CRM screens show it, so that an action never reaches an
/// address it cannot read: the same 404 for another org's contact, a contact given only at a house it does not reach, and one of an erased
/// guest.
/// </summary>
[ApiController]
[Route("api/crm/contacts")]
[FeatureGate(FeatureFlags.CrmMarketing)]
[Authorize(Policy = CasazenPolicies.GuestWrite)]
public class CrmContactsController(
    IMarketingConfirmationService confirmation,
    ICrmProfileReadService profiles,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    ILogger<CrmContactsController> logger,
    IFeatureFlags featureFlags) : ControllerBase
{
    [HttpPost("{id:guid}/send-confirmation")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SendConfirmation(Guid id, CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return Forbid();

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
        if (scope is null)
            return Forbid();

        if (!await IsInReachAsync(scope, id, cancellationToken))
            throw ContactNotFound();

        switch (await confirmation.SendConfirmationAsync(orgId.Value, id, MarketingConfirmationTrigger.Host, cancellationToken))
        {
            case MarketingConfirmationSendOutcome.Queued:
                logger.LogInformation("Marketing confirmation of contact {ContactId} requested by the host of org {OrgId}", id, orgId.Value);
                return Accepted(new SendConfirmationResponse(true));
            case MarketingConfirmationSendOutcome.TooSoon:
                return Accepted(new SendConfirmationResponse(false));
            case MarketingConfirmationSendOutcome.ContactNotFound:
                throw ContactNotFound();
            case MarketingConfirmationSendOutcome.NotRequired:
                throw new DomainRuleException(
                    "crm_confirmation_not_required",
                    CrmReachability.For(featureFlags).CheckInSoftOptIn ? "CrmConfirmationNotRequiredStay" : "CrmConfirmationNotRequired");
            case MarketingConfirmationSendOutcome.LimitReached:
                throw new DomainConflictException("crm_confirmation_limit_reached", "CrmConfirmationLimitReached");
            case MarketingConfirmationSendOutcome.Suppressed:
                throw new DomainConflictException("crm_contact_suppressed", "CrmContactSuppressed");
            default:
                return this.ApiProblem(
                    StatusCodes.Status503ServiceUnavailable, "marketing_confirmation_unavailable", "MarketingConfirmationUnavailable");
        }
    }

    private async Task<bool> IsInReachAsync(HostScope scope, Guid contactId, CancellationToken cancellationToken)
    {
        var profilesInScope = profiles.ProfilesInScope(scope);
        return await profiles.ContactsInScope(scope)
            .AsNoTracking()
            .AnyAsync(
                contact => contact.Id == contactId
                    && (scope.IsOrgWide
                        || (contact.GuestCrmProfileId != null && profilesInScope.Any(profile => profile.Id == contact.GuestCrmProfileId))),
                cancellationToken);
    }

    private static NotFoundException ContactNotFound() =>
        new("CRM contact not found") { Code = "crm_contact_not_found", MessageKey = "CrmContactNotFound" };

    public sealed record SendConfirmationResponse(bool Sent);
}
