using Casazen.Core.Bookings.Services;
using Casazen.Core.Utilities;

namespace Casazen.Core.Payments.Services;

public enum PaymentReceivableStatus
{
    Overdue,
    DueSoon,
    Upcoming,
    FromChannel,
}

public enum PaymentReceivableFilter
{
    All,
    Overdue,
    DueSoon,
    LinkSent,
    FromGuest,
    FromChannel,
}

public sealed record PaymentReceivableStay(
    Guid BookingId,
    string BookingCode,
    Guid PropertyId,
    string PropertyName,
    string Timezone,
    string GuestName,
    DateTime CheckIn,
    DateTime CheckOut,
    DateTime? PaymentLinkSentAt,
    BookingMoneySummary Money);

public sealed record PaymentReceivable(
    Guid BookingId,
    string BookingCode,
    Guid PropertyId,
    string PropertyName,
    string GuestName,
    DateOnly CheckIn,
    DateOnly CheckOut,
    BookingMoneyPayer Payer,
    DateOnly DueDate,
    string Currency,
    decimal Total,
    decimal Collected,
    decimal Amount,
    PaymentReceivableStatus Status,
    DateTime? PaymentLinkSentAt);

public sealed record PaymentReceivableCurrencyTotal(string Currency, decimal Amount, int Count, decimal OverdueAmount, int OverdueCount);

public sealed record PaymentReceivableList(
    IReadOnlyList<PaymentReceivable> Items,
    int TotalCount,
    int Page,
    int PageSize,
    IReadOnlyList<PaymentReceivableCurrencyTotal> Totals,
    IReadOnlyDictionary<PaymentReceivableFilter, int>? Counts = null);

public sealed record PaymentReceivableQuery(Guid? PropertyId, PaymentReceivableFilter Filter, int Page, int PageSize)
{
    public const int DefaultPageSize = 50;

    public const int MaxPageSize = 200;
}

// What the guests and the channels still owe, one row per payer of a stay. Amounts in different currencies are never added up: the totals are per currency.
public static class PaymentReceivableRules
{
    public const int DueSoonDays = 7;

    // Older stays still owing are past any reminder the host would send from this list; their booking keeps the amount.
    public const int LookbackDays = 365;

    public static IReadOnlyList<PaymentReceivable> Build(IEnumerable<PaymentReceivableStay> stays, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(stays);
        return stays
            .SelectMany(stay => Of(stay, nowUtc))
            .OrderBy(r => r.DueDate)
            .ThenBy(r => r.Currency, StringComparer.Ordinal)
            .ThenBy(r => r.BookingCode, StringComparer.Ordinal)
            .ThenBy(r => r.Payer)
            .ToList();
    }

    public static IEnumerable<PaymentReceivable> Filter(IEnumerable<PaymentReceivable> receivables, PaymentReceivableFilter filter) => filter switch
    {
        PaymentReceivableFilter.Overdue => receivables.Where(r => r.Status == PaymentReceivableStatus.Overdue),
        PaymentReceivableFilter.DueSoon => receivables.Where(r => r.Status == PaymentReceivableStatus.DueSoon),
        PaymentReceivableFilter.LinkSent => receivables.Where(r => r.Payer == BookingMoneyPayer.Guest && r.PaymentLinkSentAt is not null),
        PaymentReceivableFilter.FromGuest => receivables.Where(r => r.Payer == BookingMoneyPayer.Guest),
        PaymentReceivableFilter.FromChannel => receivables.Where(r => r.Payer == BookingMoneyPayer.Channel),
        _ => receivables,
    };

    // Each filter counted on the same rows, before any filter is applied, so a chip says what it would show next to the one selected.
    public static IReadOnlyDictionary<PaymentReceivableFilter, int> Counts(IReadOnlyCollection<PaymentReceivable> receivables)
    {
        ArgumentNullException.ThrowIfNull(receivables);
        return Enum.GetValues<PaymentReceivableFilter>().ToDictionary(filter => filter, filter => Filter(receivables, filter).Count());
    }

    public static IReadOnlyList<PaymentReceivableCurrencyTotal> Totals(IEnumerable<PaymentReceivable> receivables) =>
        receivables
            .GroupBy(r => r.Currency, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var overdue = g.Where(r => r.Status == PaymentReceivableStatus.Overdue).ToList();
                return new PaymentReceivableCurrencyTotal(g.Key, Round(g.Sum(r => r.Amount)), g.Count(), Round(overdue.Sum(r => r.Amount)), overdue.Count);
            })
            .ToList();

    private static IEnumerable<PaymentReceivable> Of(PaymentReceivableStay stay, DateTime nowUtc)
    {
        var dueDate = DateOnly.FromDateTime(stay.CheckIn);
        if (stay.Money.ToCollectFromGuest > 0m)
            yield return Row(stay, BookingMoneyPayer.Guest, stay.Money.ToCollectFromGuest, dueDate, GuestStatus(dueDate, TodayAt(stay, nowUtc)));
        if (stay.Money.ToCollectFromChannel > 0m)
            yield return Row(stay, BookingMoneyPayer.Channel, stay.Money.ToCollectFromChannel, dueDate, PaymentReceivableStatus.FromChannel);
    }

    // The guest pays at the latest on arrival, on the calendar of the house.
    private static PaymentReceivableStatus GuestStatus(DateOnly dueDate, DateOnly today) =>
        dueDate < today ? PaymentReceivableStatus.Overdue
        : dueDate <= today.AddDays(DueSoonDays) ? PaymentReceivableStatus.DueSoon
        : PaymentReceivableStatus.Upcoming;

    private static DateOnly TodayAt(PaymentReceivableStay stay, DateTime nowUtc)
    {
        var utc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var timezone = TimezoneHelper.IsValidTimezone(stay.Timezone) ? stay.Timezone : RomeCalendar.TimeZoneId;
        return DateOnly.FromDateTime(TimezoneHelper.ConvertUtcToLocal(utc, timezone));
    }

    private static PaymentReceivable Row(PaymentReceivableStay stay, BookingMoneyPayer payer, decimal amount, DateOnly dueDate, PaymentReceivableStatus status) => new(
        stay.BookingId,
        stay.BookingCode,
        stay.PropertyId,
        stay.PropertyName,
        stay.GuestName,
        DateOnly.FromDateTime(stay.CheckIn),
        DateOnly.FromDateTime(stay.CheckOut),
        payer,
        dueDate,
        stay.Money.Currency,
        stay.Money.Total,
        stay.Money.Collected,
        Round(amount),
        status,
        payer == BookingMoneyPayer.Guest ? stay.PaymentLinkSentAt : null);

    private static decimal Round(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}
