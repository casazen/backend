using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Fiscal;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The channel of the organization's electronic invoices to the SDI (decision of the product owner, 2026-12-04): <c>CasaZen</c>, whose intermediary sends them and whose cost is in
/// the subscription, or <c>Own</c>, the organization's own service (it uploads the XML and declares it sent). Reads need <c>property.read</c> and <c>payment.read</c>, like the
/// fiscal setting; the change adds <c>property.write</c> and the whole organization (403 <c>fiscal_settings_need_whole_org</c>).
/// </summary>
/// <remarks>
/// Behind <c>Features:SdiChannelChoice</c>, <c>Features:SdiSubmission</c> and <c>Features:FiscalDocumentIssuance</c>: 404 while any is off.
/// </remarks>
[ApiController]
[Route("api/fiscal/sdi/channel")]
[Authorize(Policy = "RequireContext:short-rent:property.read")]
[Authorize(Policy = CasazenPolicies.PaymentRead)]
[FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
[FeatureGate(FeatureFlags.SdiSubmission)]
[FeatureGate(FeatureFlags.SdiChannelChoice)]
public class SdiChannelController(
    ISdiChannelService channels,
    ISdiEInvoiceProvider provider,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    ILogger<SdiChannelController> logger) : ControllerBase
{
    /// <summary><c>{ channel, changedAt?, providerConfigured }</c>: <c>providerConfigured</c> says whether CasaZen's channel is connected in this environment.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(SdiChannelDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<SdiChannelDto>> Get(CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return Unauthorized();

        return Ok(SdiChannelDto.From(await channels.GetAsync(orgId.Value, cancellationToken), await provider.WorkspaceReadyAsync(orgId.Value, cancellationToken)));
    }

    /// <summary>
    /// <c>{ channel: "CasaZen" | "Own" }</c>; answers the channel as saved. 422 <c>sdi_channel_invalid</c>; 403 <c>fiscal_settings_need_whole_org</c> for a caller who reaches only
    /// some of the properties.
    /// </summary>
    [HttpPut]
    [Authorize(Policy = "RequireContext:short-rent:property.write")]
    [ProducesResponseType(typeof(SdiChannelDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SdiChannelDto>> Put([FromBody] SaveSdiChannelRequest request, CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return Unauthorized();

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
        if (scope is not { IsOrgWide: true })
        {
            logger.LogWarning("User {UserId} may not change the SDI channel of org {OrgId}: its scope is not the whole org", User.GetUserId(), orgId);
            return this.ApiProblem(
                StatusCodes.Status403Forbidden,
                DocumentIssuerErrorCodes.NeedsWholeOrg,
                DocumentIssuerErrorCodes.MessageKeyOf(DocumentIssuerErrorCodes.NeedsWholeOrg));
        }

        if (!SaveSdiChannelRequest.TryParse(request.Channel, out var channel))
        {
            return this.ApiProblem(
                StatusCodes.Status422UnprocessableEntity,
                FiscalDocumentSdiErrors.ChannelInvalid,
                FiscalDocumentSdiErrors.MessageKeyOf(FiscalDocumentSdiErrors.ChannelInvalid));
        }

        var saved = await channels.SetAsync(orgId.Value, channel, User.GetUserId(), cancellationToken);
        return Ok(SdiChannelDto.From(saved, await provider.WorkspaceReadyAsync(orgId.Value, cancellationToken)));
    }
}
