using Casazen.Core.Billing.Models;

namespace Casazen.Infrastructure.Billing.External;

public sealed record StripeSetupAttempt(string Id, string? CustomerId, string Status, string? PaymentMethodId, string? OrgId);

public sealed record StripeInvoiceState(string Id, string? CustomerId, string Status, long AmountRemaining);

public interface IStripeCustomerBilling
{
    Task<IReadOnlyList<PaidSubscriptionInvoice>> ListPaidAsync(string customerId, CancellationToken ct);

    Task<SubscriptionPaymentState> ReadAsync(string customerId, CancellationToken ct);

    Task<(string Id, string ClientSecret)> CreateSetupIntentAsync(string customerId, Guid orgId, CancellationToken ct);

    Task<StripeSetupAttempt?> GetSetupIntentAsync(string setupIntentId, CancellationToken ct);

    Task MakeDefaultAsync(string customerId, string paymentMethodId, CancellationToken ct);

    Task<StripeInvoiceState?> GetInvoiceAsync(string invoiceId, CancellationToken ct);

    Task<InvoicePaymentResult> PayAsync(string invoiceId, string paymentMethodId, CancellationToken ct);
}
