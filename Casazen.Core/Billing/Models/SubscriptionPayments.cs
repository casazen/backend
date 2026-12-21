namespace Casazen.Core.Billing.Models;

public sealed record PaymentCard(string PaymentMethodId, string Type, string? Brand, string Last4, int? ExpMonth, int? ExpYear);

public sealed record OpenSubscriptionInvoice(
    string Id, string? Number, long AmountDue, string Currency, DateTime CreatedAt, DateTime? DueDate, DateTime? PeriodStart, DateTime? PeriodEnd,
    bool FromSubscription);

public sealed record SubscriptionPaymentState(PaymentCard? Card, bool AutomaticCharge, IReadOnlyList<OpenSubscriptionInvoice> OpenInvoices);

public sealed record PaidSubscriptionInvoice(string Number, long AmountPaid, string Currency, DateTime PaidAt, string? PdfUrl);

public sealed record SubscriptionPaymentSummary(SubscriptionPaymentState State, string PublishableKey,
    IReadOnlyList<PaidSubscriptionInvoice>? PaidInvoices = null);

public sealed record CardSetup(string SetupIntentId, string ClientSecret, string PublishableKey);

public enum InvoicePaymentOutcome
{
    Paid,
    Processing,
    RequiresAction,
    Declined,
}

public sealed record InvoicePaymentResult(InvoicePaymentOutcome Outcome, string? ClientSecret = null, string? DeclineCode = null);
