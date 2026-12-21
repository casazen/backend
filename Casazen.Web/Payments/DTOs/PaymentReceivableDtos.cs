using Casazen.Core.Bookings.Services;
using Casazen.Core.Payments.Services;

namespace Casazen.Web.Payments.DTOs;

public sealed record PaymentReceivableDto(
    Guid BookingId,
    string BookingCode,
    Guid PropertyId,
    string PropertyName,
    string GuestName,
    DateOnly CheckInDate,
    DateOnly CheckOutDate,
    string Payer,
    DateOnly DueDate,
    string Currency,
    decimal Total,
    decimal Collected,
    decimal Amount,
    string Status,
    DateTime? PaymentLinkSentAt)
{
    public static PaymentReceivableDto From(PaymentReceivable receivable) => new(
        receivable.BookingId,
        receivable.BookingCode,
        receivable.PropertyId,
        receivable.PropertyName,
        receivable.GuestName,
        receivable.CheckIn,
        receivable.CheckOut,
        receivable.Payer == BookingMoneyPayer.Guest ? "guest" : "channel",
        receivable.DueDate,
        receivable.Currency,
        receivable.Total,
        receivable.Collected,
        receivable.Amount,
        PaymentReceivableDtoNames.Status(receivable.Status),
        receivable.PaymentLinkSentAt);
}

public sealed record PaymentReceivableTotalDto(string Currency, decimal Amount, int Count, decimal OverdueAmount, int OverdueCount)
{
    public static PaymentReceivableTotalDto From(PaymentReceivableCurrencyTotal total) =>
        new(total.Currency, total.Amount, total.Count, total.OverdueAmount, total.OverdueCount);
}

public sealed record PaymentReceivablePageDto(
    IReadOnlyList<PaymentReceivableDto> Items, int TotalCount, int Page, int PageSize, IReadOnlyList<PaymentReceivableTotalDto> Totals)
{
    public static PaymentReceivablePageDto From(PaymentReceivableList list) => new(
        list.Items.Select(PaymentReceivableDto.From).ToList(),
        list.TotalCount,
        list.Page,
        list.PageSize,
        list.Totals.Select(PaymentReceivableTotalDto.From).ToList());
}

public static class PaymentReceivableDtoNames
{
    private static readonly Dictionary<string, PaymentReceivableFilter> Filters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["all"] = PaymentReceivableFilter.All,
        ["overdue"] = PaymentReceivableFilter.Overdue,
        ["due_soon"] = PaymentReceivableFilter.DueSoon,
        ["link_sent"] = PaymentReceivableFilter.LinkSent,
        ["from_guest"] = PaymentReceivableFilter.FromGuest,
        ["from_channel"] = PaymentReceivableFilter.FromChannel,
    };

    public static bool TryParseFilter(string? value, out PaymentReceivableFilter filter)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            filter = PaymentReceivableFilter.All;
            return true;
        }

        return Filters.TryGetValue(value.Trim(), out filter);
    }

    public static string Status(PaymentReceivableStatus status) => status switch
    {
        PaymentReceivableStatus.Overdue => "overdue",
        PaymentReceivableStatus.DueSoon => "due_soon",
        PaymentReceivableStatus.FromChannel => "from_channel",
        _ => "upcoming",
    };
}
