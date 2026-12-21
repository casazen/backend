using System.ComponentModel.DataAnnotations;
using Casazen.Core.Billing.Models;

namespace Casazen.Web.Billing.DTOs;

public sealed record PaymentCardDto(string Type, string? Brand, string Last4, int? ExpMonth, int? ExpYear);

public sealed record OpenInvoiceDto(
    string Id, string? Number, long AmountDue, string Currency, DateTime CreatedAt, DateTime? DueDate, DateTime? PeriodStart, DateTime? PeriodEnd,
    bool Overdue, bool FromSubscription);

public sealed record SubscriptionPaymentDto(PaymentCardDto? Card, bool AutomaticCharge, IReadOnlyList<OpenInvoiceDto> OpenInvoices, string PublishableKey,
    IReadOnlyList<PaidSubscriptionInvoice>? PaidInvoices = null)
{
    public static SubscriptionPaymentDto From(SubscriptionPaymentSummary summary, DateTime now) => new(
        summary.State.Card is { } card ? new PaymentCardDto(card.Type, card.Brand, card.Last4, card.ExpMonth, card.ExpYear) : null,
        summary.State.AutomaticCharge,
        summary.State.OpenInvoices.Select(i => new OpenInvoiceDto(
            i.Id, i.Number, i.AmountDue, i.Currency, i.CreatedAt, i.DueDate, i.PeriodStart, i.PeriodEnd, i.DueDate < now, i.FromSubscription)).ToList(),
        summary.PublishableKey, summary.PaidInvoices);
}

public sealed record CardSetupDto(string SetupIntentId, string ClientSecret, string PublishableKey);

public sealed class SaveCardRequest
{
    [Required]
    [StringLength(255)]
    public string SetupIntentId { get; init; } = string.Empty;
}

public sealed record InvoicePaymentDto(string Outcome, string? ClientSecret, string? DeclineCode)
{
    public static InvoicePaymentDto From(InvoicePaymentResult result) => new(
        result.Outcome switch
        {
            InvoicePaymentOutcome.Paid => "paid",
            InvoicePaymentOutcome.RequiresAction => "requires_action",
            InvoicePaymentOutcome.Declined => "declined",
            _ => "processing",
        },
        result.ClientSecret,
        result.DeclineCode);
}
