using System.Net;
using Casazen.Core.Billing.Models;
using Microsoft.Extensions.Configuration;
using Stripe;

namespace Casazen.Infrastructure.Billing.External;

public sealed class StripeCustomerBilling(IConfiguration configuration) : IStripeCustomerBilling
{
    internal const string OrgKey = "casazenCardSetupOrg";
    private const int OpenInvoiceLimit = 24;
    private static readonly string[] LiveStatuses = ["active", "trialing", "past_due", "unpaid", "incomplete"];

    private StripeClient Client => new(configuration["Stripe:SecretKey"]);

    public async Task<IReadOnlyList<PaidSubscriptionInvoice>> ListPaidAsync(string customerId, CancellationToken ct)
    {
        var invoices = await new InvoiceService(Client).ListAsync(new InvoiceListOptions
        {
            Customer = customerId,
            Status = "paid",
            Limit = 24,
        }, cancellationToken: ct);
        return invoices.Data
            .Where(i => i.CustomerId == customerId && i.AmountPaid > 0 && i.StatusTransitions?.PaidAt is not null)
            .Select(i => new PaidSubscriptionInvoice(i.Number ?? i.Id, i.AmountPaid, i.Currency,
                i.StatusTransitions.PaidAt!.Value, i.InvoicePdf))
            .OrderByDescending(i => i.PaidAt)
            .ToList();
    }

    public async Task<SubscriptionPaymentState> ReadAsync(string customerId, CancellationToken ct)
    {
        var client = Client;
        var customer = await new CustomerService(client).GetAsync(customerId,
            new CustomerGetOptions { Expand = ["invoice_settings.default_payment_method"] }, cancellationToken: ct);
        var subscriptions = await LiveSubscriptionsAsync(client, customerId, ct);
        var method = customer.InvoiceSettings?.DefaultPaymentMethod
            ?? subscriptions.Select(s => s.DefaultPaymentMethod).FirstOrDefault(m => m is not null);

        var invoices = await new InvoiceService(client).ListAsync(new InvoiceListOptions
        {
            Customer = customerId,
            Status = "open",
            Limit = OpenInvoiceLimit,
        }, cancellationToken: ct);

        var card = Card(method);
        var automatic = card is not null && subscriptions.Count > 0 &&
            subscriptions.All(s => s.CollectionMethod == "charge_automatically");
        return new SubscriptionPaymentState(card, automatic, invoices.Data
            .Where(i => i.AmountRemaining > 0)
            .OrderBy(i => i.DueDate ?? i.Created)
            .Select(i => new OpenSubscriptionInvoice(
                i.Id, i.Number, i.AmountRemaining, i.Currency, i.Created, i.DueDate,
                i.Lines?.Data?.Select(l => l.Period?.Start).Min(), i.Lines?.Data?.Select(l => l.Period?.End).Max(),
                i.Parent?.SubscriptionDetails?.SubscriptionId is not null))
            .ToList());
    }

    public async Task<(string Id, string ClientSecret)> CreateSetupIntentAsync(string customerId, Guid orgId, CancellationToken ct)
    {
        var intent = await new SetupIntentService(Client).CreateAsync(new SetupIntentCreateOptions
        {
            Customer = customerId,
            Usage = "off_session",
            PaymentMethodTypes = ["card"],
            Metadata = new Dictionary<string, string> { [OrgKey] = orgId.ToString() },
        }, cancellationToken: ct);
        return (intent.Id, intent.ClientSecret);
    }

    public async Task<StripeSetupAttempt?> GetSetupIntentAsync(string setupIntentId, CancellationToken ct)
    {
        try
        {
            var intent = await new SetupIntentService(Client).GetAsync(setupIntentId, cancellationToken: ct);
            return new StripeSetupAttempt(intent.Id, intent.CustomerId, intent.Status, intent.PaymentMethodId,
                intent.Metadata?.GetValueOrDefault(OrgKey));
        }
        catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task MakeDefaultAsync(string customerId, string paymentMethodId, CancellationToken ct)
    {
        var client = Client;
        await new CustomerService(client).UpdateAsync(customerId, new CustomerUpdateOptions
        {
            InvoiceSettings = new CustomerInvoiceSettingsOptions { DefaultPaymentMethod = paymentMethodId },
        }, cancellationToken: ct);

        // A subscription sold by invoice keeps waiting for a manual payment at every renewal: with a card on file the renewals are charged.
        foreach (var subscription in await LiveSubscriptionsAsync(client, customerId, ct))
        {
            await new SubscriptionService(client).UpdateAsync(subscription.Id, new SubscriptionUpdateOptions
            {
                DefaultPaymentMethod = paymentMethodId,
                CollectionMethod = "charge_automatically",
            }, cancellationToken: ct);
        }
    }

    public async Task<StripeInvoiceState?> GetInvoiceAsync(string invoiceId, CancellationToken ct)
    {
        try
        {
            var invoice = await new InvoiceService(Client).GetAsync(invoiceId, cancellationToken: ct);
            return new StripeInvoiceState(invoice.Id, invoice.CustomerId, invoice.Status, invoice.AmountRemaining);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<InvoicePaymentResult> PayAsync(string invoiceId, string paymentMethodId, CancellationToken ct)
    {
        var client = Client;
        try
        {
            var invoice = await new InvoiceService(client).PayAsync(invoiceId,
                new InvoicePayOptions { PaymentMethod = paymentMethodId, OffSession = false }, cancellationToken: ct);
            return invoice.Status == "paid"
                ? new InvoicePaymentResult(InvoicePaymentOutcome.Paid)
                : new InvoicePaymentResult(InvoicePaymentOutcome.Processing);
        }
        catch (StripeException ex) when (ex.StripeError?.Code == "invoice_payment_intent_requires_action")
        {
            var secret = await ActionSecretAsync(client, invoiceId, ct);
            return secret is null
                ? new InvoicePaymentResult(InvoicePaymentOutcome.Processing)
                : new InvoicePaymentResult(InvoicePaymentOutcome.RequiresAction, secret);
        }
        catch (StripeException ex) when (ex.StripeError?.Type == "card_error")
        {
            return new InvoicePaymentResult(InvoicePaymentOutcome.Declined, DeclineCode: ex.StripeError.DeclineCode ?? ex.StripeError.Code);
        }
    }

    private static async Task<string?> ActionSecretAsync(StripeClient client, string invoiceId, CancellationToken ct)
    {
        var payments = await new InvoicePaymentService(client).ListAsync(new InvoicePaymentListOptions
        {
            Invoice = invoiceId,
            Expand = ["data.payment.payment_intent"],
        }, cancellationToken: ct);
        return payments.Data
            .Select(p => p.Payment?.PaymentIntent)
            .FirstOrDefault(pi => pi?.Status == "requires_action")?.ClientSecret;
    }

    private static async Task<List<Subscription>> LiveSubscriptionsAsync(StripeClient client, string customerId, CancellationToken ct)
    {
        var list = await new SubscriptionService(client).ListAsync(new SubscriptionListOptions
        {
            Customer = customerId,
            Status = "all",
            Limit = 20,
            Expand = ["data.default_payment_method"],
        }, cancellationToken: ct);
        return list.Data.Where(s => LiveStatuses.Contains(s.Status)).ToList();
    }

    private static PaymentCard? Card(PaymentMethod? method) => method switch
    {
        { Card: { } card } => new PaymentCard(method.Id, "card", card.Brand, card.Last4, (int)card.ExpMonth, (int)card.ExpYear),
        { SepaDebit: { } sepa } => new PaymentCard(method.Id, "sepa_debit", null, sepa.Last4, null, null),
        _ => null,
    };
}
