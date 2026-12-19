using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities;

namespace Casazen.Web.Payments.DTOs;

public sealed class VoidPaymentRequest
{
    [MaxLength(Payment.VoidReasonMaxLength, ErrorMessage = "PaymentVoidReasonTooLong")]
    public string? Reason { get; set; }
}

public sealed record VoidedPaymentDto(Guid Id, Guid BookingId, decimal Amount, PaymentMethod Method, PaymentStatus Status, DateTime VoidedAt, string? Reason)
{
    public static VoidedPaymentDto From(Payment payment) =>
        new(payment.Id, payment.BookingId, payment.Amount, payment.Method, payment.Status, payment.VoidedAt ?? payment.UpdatedAt, payment.VoidReason);
}
