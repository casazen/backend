using Casazen.Core.Billing.Contracts;
using Casazen.Core.Features;
using Casazen.Web.Authorization;
using Casazen.Web.Billing.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Billing.Controllers;

[ApiController]
[FeatureGate(FeatureFlags.SubscriptionInAppPayments)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(4096)]
public sealed class SubscriptionPaymentController(
    IOrgContextResolver host,
    ISupplierOrgContextResolver supplier,
    ISubscriptionPaymentService payments,
    TimeProvider clock,
    ILogger<SubscriptionPaymentController> logger) : ControllerBase
{
    private const string HostBase = "api/billing/payment";
    private const string SupplierBase = "api/supplier/billing/payment";

    [HttpGet(HostBase)]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostSummary(CancellationToken ct) => await Summary(await host.GetOrProvisionOrgIdAsync(ct), ct);

    [HttpGet(SupplierBase)]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierSummary(CancellationToken ct) => await Summary(await supplier.GetLinkedSupplierOrgIdAsync(ct), ct);

    [HttpPost(HostBase + "/card-setup")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostCardSetup(CancellationToken ct) => await CardSetup(await host.GetOrProvisionOrgIdAsync(ct), ct);

    [HttpPost(SupplierBase + "/card-setup")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierCardSetup(CancellationToken ct) => await CardSetup(await supplier.GetLinkedSupplierOrgIdAsync(ct), ct);

    [HttpPut(HostBase + "/card")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostSaveCard(SaveCardRequest request, CancellationToken ct) =>
        await SaveCard(await host.GetOrProvisionOrgIdAsync(ct), request, ct);

    [HttpPut(SupplierBase + "/card")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierSaveCard(SaveCardRequest request, CancellationToken ct) =>
        await SaveCard(await supplier.GetLinkedSupplierOrgIdAsync(ct), request, ct);

    [HttpPost(HostBase + "/invoices/{invoiceId}/pay")]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<IActionResult> HostPay(string invoiceId, CancellationToken ct) => await Pay(await host.GetOrProvisionOrgIdAsync(ct), invoiceId, ct);

    [HttpPost(SupplierBase + "/invoices/{invoiceId}/pay")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    public async Task<IActionResult> SupplierPay(string invoiceId, CancellationToken ct) => await Pay(await supplier.GetLinkedSupplierOrgIdAsync(ct), invoiceId, ct);

    private Task<IActionResult> Summary(Guid? orgId, CancellationToken ct) =>
        Stripe(orgId, async id => Ok(SubscriptionPaymentDto.From(await payments.SummaryAsync(id, ct), clock.GetUtcNow().UtcDateTime)));

    private Task<IActionResult> CardSetup(Guid? orgId, CancellationToken ct) =>
        Stripe(orgId, async id =>
        {
            var setup = await payments.StartCardSetupAsync(id, ct);
            return Ok(new CardSetupDto(setup.SetupIntentId, setup.ClientSecret, setup.PublishableKey));
        });

    private Task<IActionResult> SaveCard(Guid? orgId, SaveCardRequest request, CancellationToken ct) =>
        Stripe(orgId, async id => Ok(SubscriptionPaymentDto.From(await payments.SaveCardAsync(id, request.SetupIntentId, ct), clock.GetUtcNow().UtcDateTime)));

    private Task<IActionResult> Pay(Guid? orgId, string invoiceId, CancellationToken ct) =>
        Stripe(orgId, async id => Ok(InvoicePaymentDto.From(await payments.PayInvoiceAsync(id, invoiceId, ct))));

    private async Task<IActionResult> Stripe(Guid? orgId, Func<Guid, Task<IActionResult>> action)
    {
        if (orgId is not { } id)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");
        try
        {
            return await action(id);
        }
        catch (global::Stripe.StripeException ex)
        {
            logger.LogError(ex, "Stripe refused a subscription payment request of org {OrgId}", id);
            return this.ApiProblem(StatusCodes.Status503ServiceUnavailable, "subscription_payments_unavailable", "SubscriptionPaymentsUnavailable");
        }
    }
}
