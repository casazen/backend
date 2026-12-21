using Casazen.Core.Billing.Contracts;
using Casazen.Core.Billing.Models;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Billing.External;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Billing.Services;

public sealed class SubscriptionPaymentService(
    AppDbContext db,
    IStripeCustomerBilling stripe,
    IConfiguration configuration,
    ILogger<SubscriptionPaymentService> logger) : ISubscriptionPaymentService
{
    public const string NoCustomerCode = "billing_no_customer";
    public const string UnavailableCode = "subscription_payments_unavailable";
    public const string SetupInvalidCode = "card_setup_invalid";
    public const string NotPayableCode = "subscription_invoice_not_payable";
    public const string NoCardCode = "payment_method_missing";

    public async Task<SubscriptionPaymentSummary> SummaryAsync(Guid orgId, CancellationToken ct)
    {
        var key = PublishableKey();
        var customer = await CustomerAsync(orgId, ct);
        var state = await stripe.ReadAsync(customer, ct);
        try
        {
            return new SubscriptionPaymentSummary(state, key, await stripe.ListPaidAsync(customer, ct));
        }
        catch (Stripe.StripeException ex)
        {
            logger.LogWarning("Stripe payment history unavailable for org {OrgId} ({Status})", orgId, ex.HttpStatusCode);
            return new SubscriptionPaymentSummary(state, key);
        }
    }

    public async Task<CardSetup> StartCardSetupAsync(Guid orgId, CancellationToken ct)
    {
        var key = PublishableKey();
        var customer = await CustomerAsync(orgId, ct);
        var (id, secret) = await stripe.CreateSetupIntentAsync(customer, orgId, ct);
        return new CardSetup(id, secret, key);
    }

    public async Task<SubscriptionPaymentSummary> SaveCardAsync(Guid orgId, string setupIntentId, CancellationToken ct)
    {
        var key = PublishableKey();
        var customer = await CustomerAsync(orgId, ct);
        var attempt = string.IsNullOrWhiteSpace(setupIntentId) ? null : await stripe.GetSetupIntentAsync(setupIntentId.Trim(), ct);
        // The setup intent comes from the browser: only one this org started for its own customer and Stripe confirmed may become its card.
        if (attempt is not { Status: "succeeded", PaymentMethodId: { Length: > 0 } method } ||
            attempt.CustomerId != customer || attempt.OrgId != orgId.ToString())
            throw new DomainRuleException(SetupInvalidCode, "SubscriptionCardSetupInvalid");

        await stripe.MakeDefaultAsync(customer, method, ct);
        logger.LogInformation("Org {OrgId} saved a payment method for its subscription (setup {SetupIntentId})", orgId, attempt.Id);
        return new SubscriptionPaymentSummary(await stripe.ReadAsync(customer, ct), key);
    }

    public async Task<InvoicePaymentResult> PayInvoiceAsync(Guid orgId, string invoiceId, CancellationToken ct)
    {
        var customer = await CustomerAsync(orgId, ct);
        var invoice = string.IsNullOrWhiteSpace(invoiceId) ? null : await stripe.GetInvoiceAsync(invoiceId.Trim(), ct);
        if (invoice is not null && invoice.CustomerId == customer && invoice.Status == "paid")
            return new InvoicePaymentResult(InvoicePaymentOutcome.Paid);
        if (invoice is not { Status: "open", AmountRemaining: > 0 } || invoice.CustomerId != customer)
            throw new DomainConflictException(NotPayableCode, "SubscriptionInvoiceNotPayable");

        var state = await stripe.ReadAsync(customer, ct);
        if (state.Card is null)
            throw new DomainConflictException(NoCardCode, "SubscriptionPaymentMethodMissing");

        var result = await stripe.PayAsync(invoice.Id, state.Card.PaymentMethodId, ct);
        logger.LogInformation("Org {OrgId} paid invoice {InvoiceId} from CasaZen: {Outcome}", orgId, invoice.Id, result.Outcome);
        return result;
    }

    private async Task<string> CustomerAsync(Guid orgId, CancellationToken ct) =>
        await db.Orgs.AsNoTracking().Where(o => o.Id == orgId && o.IsActive).Select(o => o.StripeCustomerId).SingleOrDefaultAsync(ct) is { Length: > 0 } customer
            ? customer
            : throw new DomainConflictException(NoCustomerCode, "BillingNoStripeCustomer");

    private string PublishableKey() =>
        configuration["Stripe:PublishableKey"]?.Trim() is { Length: > 0 } key && !string.IsNullOrWhiteSpace(configuration["Stripe:SecretKey"])
            ? key
            : throw new DomainConflictException(UnavailableCode, "SubscriptionPaymentsUnavailable");
}
