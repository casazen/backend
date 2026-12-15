using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Billing;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

/// <summary>
/// What the add-ons of the offer of 2026-12 have used this month: the AI credit (DEC-GEN-90) and the SDI sends (DEC-GEN-91), and the purchase of an AI top-up.
/// Each part is null while its feature flag is off, or when the org has not got the add-on.
/// </summary>
[ApiController]
[Route("api/billing")]
public sealed class AddonUsageController(
    IOrgContextResolver orgContextResolver,
    AppDbContext db,
    IOrgAiCredit aiCredit,
    IStripeBillingService stripeBillingService,
    IFeatureFlags featureFlags,
    PublicSiteLinks publicSiteLinks,
    IConfiguration configuration) : ControllerBase
{
    public const string TopUpUnavailableCode = "ai_credit_topup_unavailable";

    [HttpGet("addon-usage")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<ActionResult<AddonUsageDto>> Get(CancellationToken ct)
    {
        var org = await OrgAsync(ct);
        if (org is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        var modules = CommercialEntitlements.Resolve(org, configuration).Modules;
        AiCreditDto? ai = null;
        if (featureFlags.IsEnabled(FeatureFlags.AiTokenCredit) && org.CommercialSignupJson is not null && modules.Contains(CommercialAddon.Ai))
        {
            var status = await aiCredit.GetAsync(org.Id, ct);
            ai = new AiCreditDto(status.Period, status.IncludedTokens, status.TopUpTokens, status.UsedTokens, status.RemainingTokens,
                OrgAiCreditService.TopUpTokens(configuration), TopUpPrice() is not null);
        }

        SdiSendsDto? sdi = null;
        if (!CommercialPricing.SeparateSdi(configuration) && featureFlags.IsEnabled(FeatureFlags.SdiSendMetering) && modules.Contains(CommercialAddon.Sdi))
        {
            var month = await SdiSendUsage.MonthAsync(db, configuration, org.Id, SdiSendUsage.PeriodOf(DateTime.UtcNow), ct);
            sdi = new SdiSendsDto(month.Period, month.Sent, month.Included, month.Excess);
        }

        return Ok(new AddonUsageDto(ai, sdi));
    }

    [HttpPost("ai-credit/top-up")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<ActionResult<CheckoutSessionResponse>> TopUp(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreatePortalSessionRequest? request,
        CancellationToken ct)
    {
        if (!publicSiteLinks.IsConfigured)
            return this.ApiProblem(StatusCodes.Status503ServiceUnavailable, "billing_return_url_not_configured", "BillingReturnUrlNotConfigured");
        var returnPath = string.IsNullOrWhiteSpace(request?.ReturnPath) ? null : request.ReturnPath.Trim();
        if (returnPath is not null && !PublicSiteLinks.IsBillingReturnPagePath(returnPath))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingReturnPathNotAllowed");

        var org = await OrgAsync(ct);
        if (org is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");
        if (!featureFlags.IsEnabled(FeatureFlags.AiTokenCredit) || TopUpPrice() is not { } price ||
            org.CommercialSignupJson is null || !CommercialModuleAccess.Allows(org, CommercialAddon.Ai, configuration))
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, TopUpUnavailableCode, "AiCreditTopUpUnavailable");

        var url = await stripeBillingService.CreateAiCreditTopUpCheckoutAsync(org, price, OrgAiCreditService.TopUpTokens(configuration),
            publicSiteLinks.BillingCheckoutSuccess(returnPath), publicSiteLinks.BillingCheckoutCancel(returnPath), ct);
        return Ok(new CheckoutSessionResponse { CheckoutUrl = url });
    }

    private string? TopUpPrice() => CommercialPricing.Valid(configuration["Billing:AiCredit:TopUpPriceId"]);

    private async Task<Casazen.Core.Entities.Org?> OrgAsync(CancellationToken ct) =>
        await orgContextResolver.GetOrProvisionOrgIdAsync(ct) is Guid orgId
            ? await db.Orgs.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, ct)
            : null;
}
