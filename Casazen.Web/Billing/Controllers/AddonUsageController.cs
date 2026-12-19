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
        if (featureFlags.IsEnabled(FeatureFlags.AiTokenCredit) && AiCreditOffer.Counts(org, featureFlags) && modules.Contains(CommercialAddon.Ai))
        {
            var status = await aiCredit.GetAsync(org.Id, ct);
            ai = new AiCreditDto(status.Period, status.IncludedTokens, status.TopUpTokens, status.UsedTokens, status.RemainingTokens,
                TopUpTokens(org), TopUpPrice(org) is not null && publicSiteLinks.IsConfigured,
                AiCreditOffer.ListPrice(org, featureFlags) ? OrgAiCreditService.BaseTopUpCents : null);
        }

        SdiSendsDto? sdi = null;
        SdiQuotaDto[]? quotas = null;
        if (!CommercialPricing.SeparateSdi(configuration) && org.CommercialCatalog == CommercialCatalogs.Base31 && modules.Contains(CommercialAddon.Sdi))
        {
            var month = await SdiDocumentQuota.MonthAsync(db, configuration, org, SdiSendUsage.PeriodOf(DateTime.UtcNow), ct);
            var available = publicSiteLinks.IsConfigured && SdiCreditCheckout.Available(org, configuration);
            quotas = month.Select(vat => new SdiQuotaDto(vat.VatNumber, vat.Period, vat.Sent, vat.Received, SdiDocumentQuota.Included,
                vat.TopUpDocuments, vat.Remaining, available, SdiDocumentQuota.TopUpSize, (long)(Base31Offer.Monthly("sdi-topup") * 100))).ToArray();
        }
        else if (!CommercialPricing.SeparateSdi(configuration) && featureFlags.IsEnabled(FeatureFlags.SdiSendMetering) && modules.Contains(CommercialAddon.Sdi))
        {
            var month = await SdiSendUsage.MonthAsync(db, configuration, org.Id, SdiSendUsage.PeriodOf(DateTime.UtcNow), ct);
            sdi = new SdiSendsDto(month.Period, month.Sent, month.Included, month.Excess);
        }

        return Ok(new AddonUsageDto(ai, sdi, quotas));
    }

    [HttpPost("sdi-credit/top-up")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<ActionResult<CheckoutSessionResponse>> TopUpSdi([FromBody] SdiCreditRequest request, CancellationToken ct)
    {
        if (!publicSiteLinks.IsConfigured)
            return this.ApiProblem(StatusCodes.Status503ServiceUnavailable, "billing_return_url_not_configured", "BillingReturnUrlNotConfigured");
        var returnPath = string.IsNullOrWhiteSpace(request.ReturnPath) ? null : request.ReturnPath.Trim();
        if (returnPath is not null && !PublicSiteLinks.IsBillingReturnPagePath(returnPath))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingReturnPathNotAllowed");

        var org = await OrgAsync(ct);
        if (org is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");
        var url = await SdiCreditCheckout.CreateAsync(db, configuration, org, request.VatNumber,
            publicSiteLinks.BillingCheckoutSuccess(returnPath), publicSiteLinks.BillingCheckoutCancel(returnPath), ct);
        if (url is null)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "sdi_credit_topup_unavailable", "SdiCreditTopUpUnavailable");
        return Ok(new CheckoutSessionResponse { CheckoutUrl = url });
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
        if (!featureFlags.IsEnabled(FeatureFlags.AiTokenCredit) || TopUpPrice(org) is not { } price ||
            !CommercialModuleAccess.Allows(org, CommercialAddon.Ai, configuration))
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, TopUpUnavailableCode, "AiCreditTopUpUnavailable");

        var url = await stripeBillingService.CreateAiCreditTopUpCheckoutAsync(org, price, TopUpTokens(org),
            publicSiteLinks.BillingCheckoutSuccess(returnPath), publicSiteLinks.BillingCheckoutCancel(returnPath), ct);
        return Ok(new CheckoutSessionResponse { CheckoutUrl = url });
    }

    private string? TopUpPrice(Casazen.Core.Entities.Org org)
    {
        if (!AiCreditOffer.ListPrice(org, featureFlags))
            return org.CommercialSignupJson is null ? null : CommercialPricing.Valid(configuration["Billing:AiCredit:TopUpPriceId"]);
        return string.IsNullOrWhiteSpace(org.StripeCustomerId) ? null : OrgAiCreditService.BaseTopUpPrice(configuration);
    }

    private long TopUpTokens(Casazen.Core.Entities.Org org) => AiCreditOffer.ListPrice(org, featureFlags)
        ? OrgAiCreditService.DefaultTopUpTokens
        : OrgAiCreditService.TopUpTokens(configuration, org.CommercialCatalog);

    private async Task<Casazen.Core.Entities.Org?> OrgAsync(CancellationToken ct) =>
        await orgContextResolver.GetOrProvisionOrgIdAsync(ct) is Guid orgId
            ? await db.Orgs.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, ct)
            : null;
}
