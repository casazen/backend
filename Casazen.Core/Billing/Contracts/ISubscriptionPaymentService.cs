using Casazen.Core.Billing.Models;

namespace Casazen.Core.Billing.Contracts;

public interface ISubscriptionPaymentService
{
    Task<SubscriptionPaymentSummary> SummaryAsync(Guid orgId, CancellationToken ct);

    Task<CardSetup> StartCardSetupAsync(Guid orgId, CancellationToken ct);

    Task<SubscriptionPaymentSummary> SaveCardAsync(Guid orgId, string setupIntentId, CancellationToken ct);

    Task<InvoicePaymentResult> PayInvoiceAsync(Guid orgId, string invoiceId, CancellationToken ct);
}
