using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Billing;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/billing")]
public class BillingController(
    IOrgContextResolver orgContextResolver,
    IOrgService orgService,
    IStripeBillingService stripeBillingService,
    IBillingCheckoutService billingCheckoutService,
    IBillingEntryGate billingEntryGate,
    PublicSiteLinks publicSiteLinks,
    IConfiguration configuration, WorkspaceSdiBillingService? workspaceSdi = null) : ControllerBase
{
    private const string ReturnUrlNotConfiguredCode = "billing_return_url_not_configured";
    private const string NoStripeCustomerCode = "billing_no_customer";

    [HttpGet("invoices")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    [FeatureGate(Casazen.Core.Features.FeatureFlags.PlatformFiscalAutomation)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Invoices([FromServices] PlatformFiscalRegister register, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        if (await orgContextResolver.GetOrProvisionOrgIdAsync(ct) is not { } orgId) return Forbid();
        return Ok(await register.ListAsync(orgId, null, null, page, ct));
    }

    [HttpGet("invoices/{id:guid}/xml")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    [FeatureGate(Casazen.Core.Features.FeatureFlags.PlatformFiscalAutomation)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> InvoiceXml(Guid id, [FromServices] PlatformFiscalRegister register, CancellationToken ct)
    {
        if (await orgContextResolver.GetOrProvisionOrgIdAsync(ct) is not { } orgId) return Forbid();
        return await register.XmlAsync(id, orgId, null, ct) is { } file
            ? File(System.Text.Encoding.UTF8.GetBytes(file.Content), "application/xml", file.FileName) : NotFound();
    }

    [HttpGet("plans")]
    [Authorize]
    public ActionResult<IEnumerable<PlanCatalogDto>> GetPlans(
        [FromServices] Casazen.Core.Features.IFeatureFlags? flags = null,
        [FromServices] Microsoft.Extensions.Localization.IStringLocalizer<Casazen.Web.Resources.SharedResources>? localizer = null) =>
        Ok(PlanCatalog.All.Select(e =>
        {
            var v38 = Casazen.Web.Billing.Mapping.PlanCatalogV38Mapping.Present(e.Tier, flags, localizer);
            var agency = e.Tier == PlanTier.Agency;
            var priceId = BillingPrices.Resolve(configuration, e.Tier);
            return new PlanCatalogDto
            {
                Tier = e.Tier.ToString(),
                DisplayName = v38?.DisplayName ?? configuration[$"Billing:Display:{e.Tier}:Name"] ?? e.DisplayName,
                AgencyTariff = agency ? new AgencyTariffDto(AgencyUsagePricing.PriceId(configuration, AgencyUsagePricing.Base) is not null, AgencyUsagePricing.Minimum, AgencyUsagePricing.QuoteFrom, AgencyUsagePricing.Bands.Select(b => new AgencyBandDto(b.UpTo, b.UnitPrice)).ToArray(), CommercialCatalogs.AgencyMinimumProperties) : null,
                PriceMonthly = configuration.GetValue<decimal>($"Billing:Display:{e.Tier}:PriceMonthly", 0m),
                PricesIncludeVat = configuration.GetValue<bool>("Billing:PricesIncludeVat"),
                Currency = "EUR",
                BillingUnit = e.Tier == PlanTier.Agency ? "room" : "plan",
                UnitAllowance = v38?.MaxProperties ?? (e.MaxProperties == int.MaxValue ? -1 : e.MaxProperties),
                Features = v38?.Description is { } description ? [description]
                    : configuration.GetSection($"Billing:Display:{e.Tier}:Features").Get<string[]>() ?? [e.Description],
                StripePriceId = priceId ?? string.Empty,
                Purchasable = priceId is not null,
                BaseOffer = v38?.Offer,
            };
        }));

    /// <summary>
    /// Starts the Stripe Checkout of a paid plan. An org that already has a subscription (active, trialing, past due,
    /// unpaid or waiting for its first payment, stored or already on Stripe) gets 409 <c>already_subscribed</c>: it
    /// changes plan or pays from the billing portal (<c>POST /api/billing/portal-session</c>), never through a second
    /// subscription (A1-10). A repeated request (double click) returns the same open session.
    /// <para>
    /// Return pages (PL-11, A1-31, PL-16): always on <c>App:PublicSiteBaseUrl</c> (<c>?checkout=success</c> /
    /// <c>?checkout=cancel</c>), on the page named by <c>returnPath</c> (the plan or billing page of the rental context the
    /// user started from, e.g. <c>/app/long-rent/settings/plan</c>) or by default on the short-rent plan page.
    /// <c>returnPath</c> must be one of <see cref="PublicSiteLinks.BillingReturnPagePaths"/>; <c>successUrl</c> and
    /// <c>cancelUrl</c> sent by the client must be absolute URLs of that same site on one of those pages. Anything else
    /// answers 400 <c>validation_error</c> before any change: Stripe never sends the browser to another site or page. A
    /// plan without a Stripe Price id in this environment answers 422 <c>billing_plan_unavailable</c>.
    /// </para>
    /// </summary>
    [HttpPost("checkout-session")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    [DesignPartnerCodeRateLimit]
    [ProducesResponseType(typeof(CheckoutSessionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<CheckoutSessionResponse>> CreateCheckoutSession(
        [FromBody] CreateCheckoutSessionRequest request,
        CancellationToken ct)
    {
        if (!PlanCatalog.TryParseTier(request.PlanTier, out var planTier))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingPlanTierUnknown");

        if (request.CommercialSignup is { } selected && selected.PlanTier != request.PlanTier)
            return BadRequest(new { code = "commercial_selection_invalid" });

        if (string.IsNullOrWhiteSpace(request.BillingCountry) || request.BillingCountry.Trim().Length != 2)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingCountryInvalid");

        if (!publicSiteLinks.IsConfigured)
        {
            return this.ApiProblem(
                StatusCodes.Status503ServiceUnavailable,
                ReturnUrlNotConfiguredCode,
                "BillingReturnUrlNotConfigured");
        }

        if (!IsAllowedReturnPath(request.ReturnPath))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingReturnPathNotAllowed");

        if (!IsAllowedReturnUrl(request.SuccessUrl) || !IsAllowedReturnUrl(request.CancelUrl))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingReturnUrlNotAllowed");

        if (request.CommercialSignup?.Catalog != CommercialCatalogs.Base31 &&
            (request.CommercialSignup?.Profile == "agency" ? AgencyUsagePricing.PriceId(configuration, AgencyUsagePricing.Base) : BillingPrices.Resolve(configuration, planTier)) is null)
        {
            return this.ApiProblem(
                StatusCodes.Status422UnprocessableEntity,
                BillingPrices.PlanUnavailableCode,
                BillingPrices.PlanUnavailableMessageKey);
        }

        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (orgId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        try
        {
            await billingEntryGate.AssertCanChargeAsync(ct);
        }
        catch (BillingGateClosedException)
        {
            return this.ApiProblem(StatusCodes.Status409Conflict, "billing_gate_closed", "BillingNotAvailable");
        }

        var org = await orgService.GetByIdAsync(orgId.Value, ct);
        if (org is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "OrganizationNotFound");

        // The selection is priced under the offer stored on the org. A legacy signup stays valid there, inclusions included.
        if (request.CommercialSignup is { } signup && signup.Validate(org.CommercialCatalog) is not null)
            return BadRequest(new { code = "commercial_selection_invalid" });
        if (request.CommercialSignup?.Addons.Any(code => CommercialPricing.SeparateFiscalModule(configuration, code) &&
            !CommercialPricing.IsIncluded(planTier, code, org.CommercialCatalog)) == true)
            return UnprocessableEntity(new { code = "commercial_addon_unavailable" });
        if (org.CommercialCatalog == CommercialCatalogs.Base31)
        {
            if (request.CommercialSignup is null || org.CommercialSignupJson is null ||
                !Base31Offer.CanSell(configuration, request.CommercialSignup))
                return UnprocessableEntity(new { code = "commercial_addon_unavailable" });
        }
        else if (!PreviousOffer.Allowed(User, configuration, org)) return Forbid();
        else if (request.CommercialSignup?.Addons.Any(code => !(request.CommercialSignup.Profile == "agency" ? AgencyUsagePricing.Available(configuration, code, org.CommercialCatalog) : CommercialPricing.IsAvailable(configuration, code, planTier, org.CommercialCatalog))) == true)
            return UnprocessableEntity(new { code = "commercial_addon_unavailable" });

        var savedSelection = CommercialSignup.Read(org.CommercialSignupJson);
        if (savedSelection is not null && request.CommercialSignup?.Fingerprint != savedSelection.Fingerprint &&
            !Base31Offer.SameProfile(savedSelection, request.CommercialSignup))
            return Conflict(new { code = "commercial_selection_changed" });

        // Refused before the billing profile changes; BillingCheckoutService checks again under the org lock and on Stripe.
        if (BillingSubscriptionPolicy.BlocksNewCheckout(org))
        {
            return this.ApiProblem(
                StatusCodes.Status409Conflict,
                BillingSubscriptionPolicy.AlreadySubscribedCode,
                BillingSubscriptionPolicy.AlreadySubscribedMessageKey);
        }

        // PL-13: the VAT id stored here is the one the user declared. The one that counts for the tax is entered in
        // Stripe Checkout (tax id collection), saved on the Stripe customer and verified by Stripe (VIES); Stripe Tax
        // computes the VAT from it. The old VIES stub accepted any value of 5+ characters.
        if (!BillingProfileValidation.IsValidVatId(request.VatId))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingVatIdInvalid");

        await orgService.UpdateBillingProfileAsync(
            org.Id,
            request.BillingCountry,
            BillingProfileValidation.NormalizeCode(request.VatId),
            cancellationToken: ct);

        var returnPath = NormalizeReturnPath(request.ReturnPath);
        var successUrl = string.IsNullOrWhiteSpace(request.SuccessUrl)
            ? publicSiteLinks.BillingCheckoutSuccess(returnPath)
            : request.SuccessUrl.Trim();
        var cancelUrl = string.IsNullOrWhiteSpace(request.CancelUrl)
            ? publicSiteLinks.BillingCheckoutCancel(returnPath)
            : request.CancelUrl.Trim();
        var url = request.CommercialSignup is { } commercialSelection
            ? await billingCheckoutService.StartCommercialCheckoutAsync(org.Id, planTier, successUrl, cancelUrl, commercialSelection, ct)
            : await billingCheckoutService.StartCheckoutAsync(org.Id, planTier, successUrl, cancelUrl, ct);
        return Ok(new CheckoutSessionResponse { CheckoutUrl = url });
    }

    /// <summary>
    /// Stripe billing portal of the org. It links back to the web app on <c>App:PublicSiteBaseUrl</c> (PL-11, A1-31): the
    /// page of the optional body's <c>returnPath</c> (one of <see cref="PublicSiteLinks.BillingReturnPagePaths"/>, PL-16),
    /// otherwise the short-rent plan page; any other path answers 400 <c>validation_error</c>. 503
    /// <c>billing_return_url_not_configured</c> when the public URL is not set (Development/Testing only).
    /// </summary>
    [HttpPost("portal-session")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<ActionResult<PortalSessionResponse>> CreatePortalSession(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreatePortalSessionRequest? request,
        CancellationToken ct)
    {
        if (!publicSiteLinks.IsConfigured)
        {
            return this.ApiProblem(
                StatusCodes.Status503ServiceUnavailable,
                ReturnUrlNotConfiguredCode,
                "BillingReturnUrlNotConfigured");
        }

        if (!IsAllowedReturnPath(request?.ReturnPath))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingReturnPathNotAllowed");

        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (orgId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        var org = await orgService.GetByIdAsync(orgId.Value, ct);
        if (org is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        if (string.IsNullOrEmpty(org.StripeCustomerId))
            return this.ApiProblem(StatusCodes.Status400BadRequest, NoStripeCustomerCode, "BillingNoStripeCustomer");

        return Ok(new PortalSessionResponse
        {
            PortalUrl = await stripeBillingService.CreatePortalSessionAsync(
                org,
                publicSiteLinks.BillingPortalReturn(NormalizeReturnPath(request?.ReturnPath)),
                ct),
        });
    }

    [HttpGet("subscription")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<ActionResult<SubscriptionDto>> GetSubscription([FromServices] CommercialAddonPurchaseService purchases, CancellationToken ct)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (orgId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        var org = await orgService.GetByIdAsync(orgId.Value, ct);
        if (org is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");
        var subscription = Map(org);
        if (workspaceSdi != null)
            subscription.EnabledAddons = (await workspaceSdi.WithSdiAsync(CommercialEntitlements.Resolve(org, configuration), org.Id, ct)).Modules;
        subscription.CommercialCatalog = org.CommercialCatalog;
        subscription.BillablePropertyCount = await purchases.BillablePropertyCountAsync(org.Id, ct);
        subscription.UsesMeteredAgencyBilling = await purchases.UsesMeteredAgencyBillingAsync(org, ct);
        return Ok(subscription);
    }

    /// <summary>
    /// Billing profile of the org (PL-13): country, declared VAT id and the data of the Italian e-invoice (SDI recipient
    /// code, PEC, codice fiscale). The VAT id is not verified here: Stripe verifies the one entered at checkout (VIES)
    /// and Stripe Tax applies the VAT; <c>viesValidated</c> is therefore always null. Name and address are collected by
    /// Stripe Checkout. E-invoice fields: omitted or null = unchanged, empty string = cleared.
    /// </summary>
    [HttpPut("profile")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<ActionResult<BillingProfileDto>> UpdateBillingProfile(
        [FromBody] UpdateBillingProfileRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.BillingCountry) || request.BillingCountry.Trim().Length != 2)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingCountryInvalid");

        if (!BillingProfileValidation.IsValidVatId(request.VatId))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingVatIdInvalid");

        var sdiRecipientCode = request.SdiRecipientCode is null ? null : BillingProfileValidation.NormalizeCode(request.SdiRecipientCode) ?? string.Empty;
        if (!BillingProfileValidation.IsValidSdiRecipientCode(sdiRecipientCode))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingSdiRecipientCodeInvalid");

        var fiscalCode = request.FiscalCode is null ? null : BillingProfileValidation.NormalizeCode(request.FiscalCode) ?? string.Empty;
        if (!BillingProfileValidation.IsValidFiscalCode(fiscalCode))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingFiscalCodeInvalid");

        var pecEmail = request.PecEmail?.Trim();
        if (!BillingProfileValidation.IsValidPecEmail(pecEmail))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingPecEmailInvalid");

        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (orgId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        var org = await orgService.UpdateBillingProfileAsync(
            orgId.Value,
            request.BillingCountry,
            BillingProfileValidation.NormalizeCode(request.VatId),
            new BillingEInvoiceDetails(sdiRecipientCode, pecEmail, fiscalCode),
            ct);
        if (org is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");

        return Ok(new BillingProfileDto
        {
            BillingCountry = org.BillingCountry ?? request.BillingCountry,
            VatId = org.VatId,
            ViesValidated = null,
            SdiRecipientCode = org.BillingSdiRecipientCode,
            PecEmail = org.BillingPecEmail,
            FiscalCode = org.BillingFiscalCode,
        });
    }

    private bool IsAllowedReturnUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) || publicSiteLinks.IsBillingReturnUrl(url);

    private static bool IsAllowedReturnPath(string? path) =>
        string.IsNullOrWhiteSpace(path) || PublicSiteLinks.IsBillingReturnPagePath(path.Trim());

    private static string? NormalizeReturnPath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : path.Trim();

    private SubscriptionDto Map(Casazen.Core.Entities.Org org) => new()
    {
        PlanTier = org.PlanTier.ToString(),
        RoomQuantity = org.CommercialRoomAllowance,
        VatCount = org.CommercialVatAllowance,
        EnabledAddons = CommercialEntitlements.Resolve(org, configuration).Modules,
        Status = org.SubscriptionStatus switch
        {
            SubscriptionStatus.Trialing => "trialing",
            SubscriptionStatus.Active => "active",
            SubscriptionStatus.PastDue => "past_due",
            SubscriptionStatus.Canceled => "canceled",
            SubscriptionStatus.Incomplete => "incomplete",
            SubscriptionStatus.Unpaid => "unpaid",
            _ => "none",
        },
        CurrentPeriodEnd = org.CurrentPeriodEnd,
        BillingCountry = org.BillingCountry,
        VatId = org.VatId,
        SdiRecipientCode = org.BillingSdiRecipientCode,
        PecEmail = org.BillingPecEmail,
        FiscalCode = org.BillingFiscalCode,
    };
}
