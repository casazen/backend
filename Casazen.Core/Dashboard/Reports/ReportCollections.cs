using System.Text.Json.Serialization;
using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Dashboard.Reports;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportPaidWith
{
    Channel,
    Card,
    BankTransfer,
    Cash,
    PayPal,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportBalanceAge
{
    NotYetDue,
    UpTo30Days,
    From31To60Days,
    Over60Days,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReportBalanceAction
{
    None,
    Remind,
    RecordPayment,
    SendPaymentLink,
}

public sealed record ReportCashIn(DateOnly Day, DateOnly CheckOut, decimal Collected, PaymentMethod Method, BookingSource Source);

public sealed record ReportCashFacts(IReadOnlyCollection<ReportCashIn> Payments, decimal Refunded, int RefundCount);

public sealed record ReportCashFigures(decimal Collected, int PaymentCount, decimal Refunded, int RefundCount, decimal? AverageDaysToCollect);

public sealed record ReportPaidWithShare(ReportPaidWith Method, decimal Amount, int PaymentCount, decimal? Share);

public sealed record ReportBalance(
    Guid BookingId,
    string BookingCode,
    string? GuestName,
    Guid PropertyId,
    string PropertyName,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] BookingSource Source,
    DateOnly CheckIn,
    DateOnly CheckOut,
    int DaysOverdue,
    decimal Amount,
    ReportBalanceAction Action,
    DateTime? PaymentLinkSentAt);

public sealed record ReportBalanceBucket(ReportBalanceAge Age, decimal Amount, int StayCount, string? OnlyGuestName);

public sealed record ReportIncoming(decimal Amount, DateOnly? By, int PaymentCount);

public sealed record ReportCollectionsView(
    ReportCashFigures Total,
    ReportCashFigures? Previous,
    IReadOnlyList<ReportPaidWithShare> PaidWith,
    DateOnly AsOf,
    IReadOnlyList<ReportBalance> Balances,
    IReadOnlyList<ReportBalanceBucket> Aging,
    decimal ToCollect,
    decimal Overdue,
    int OverdueCount,
    int OverdueOver30Count,
    ReportIncoming Incoming);

public static class ReportCollectionsRules
{
    public const int LongOverdueDays = 30;

    public static ReportCashFigures FiguresOf(ReportCashFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var received = facts.Payments.Where(p => p.Collected > 0m).ToList();
        return new ReportCashFigures(
            ReportMath.Money(facts.Payments.Sum(p => p.Collected)),
            facts.Payments.Count,
            ReportMath.Money(facts.Refunded),
            facts.RefundCount,
            // Money that came before the guest left was never waited for: it counts as zero days, so prepaid stays bring the average down.
            received.Count == 0
                ? null
                : Math.Round((decimal)received.Average(p => Math.Max(0, p.Day.DayNumber - p.CheckOut.DayNumber)), 1, MidpointRounding.AwayFromZero));
    }

    public static ReportPaidWith PaidWithOf(PaymentMethod method, BookingSource source) =>
        FiscalCopy.IsOtaBookingSource(source)
            ? ReportPaidWith.Channel
            : method switch
            {
                PaymentMethod.BankTransfer => ReportPaidWith.BankTransfer,
                PaymentMethod.CashOnArrival => ReportPaidWith.Cash,
                PaymentMethod.PayPal => ReportPaidWith.PayPal,
                _ => ReportPaidWith.Card,
            };

    public static IReadOnlyList<ReportPaidWithShare> SharesOf(IReadOnlyCollection<ReportCashIn> payments)
    {
        ArgumentNullException.ThrowIfNull(payments);

        var total = payments.Sum(p => p.Collected);
        return payments
            .GroupBy(p => PaidWithOf(p.Method, p.Source))
            .Select(g => new ReportPaidWithShare(
                g.Key, ReportMath.Money(g.Sum(p => p.Collected)), g.Count(), ReportMath.Ratio(g.Sum(p => p.Collected), total)))
            .Where(s => s.Amount > 0m)
            .OrderByDescending(s => s.Amount)
            .ThenBy(s => s.Method)
            .ToList();
    }

    public static int DaysOverdue(DateOnly checkOut, DateOnly today) =>
        HostCollectionsRules.IsOverdue(checkOut, today) ? today.DayNumber - checkOut.DayNumber : 0;

    public static ReportBalanceAge AgeOf(int daysOverdue) => daysOverdue switch
    {
        <= 0 => ReportBalanceAge.NotYetDue,
        <= 30 => ReportBalanceAge.UpTo30Days,
        <= 60 => ReportBalanceAge.From31To60Days,
        _ => ReportBalanceAge.Over60Days,
    };

    // A balance the channel manager reports is collected at the property: CasaZen can neither send a link for it nor record the payment.
    public static ReportBalanceAction ActionOf(HostBalanceRow row, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (row.Basis != HostBalanceBasis.Payments)
            return ReportBalanceAction.None;
        if (row.Overdue)
            return ReportBalanceAction.Remind;
        return row.CheckOut == today ? ReportBalanceAction.RecordPayment : ReportBalanceAction.SendPaymentLink;
    }

    public static IReadOnlyList<ReportBalance> Ordered(IEnumerable<ReportBalance> balances)
    {
        ArgumentNullException.ThrowIfNull(balances);

        return balances
            .OrderByDescending(b => b.DaysOverdue > 0)
            .ThenBy(b => b.CheckOut)
            .ThenBy(b => b.BookingCode, StringComparer.Ordinal)
            .ThenBy(b => b.BookingId)
            .ToList();
    }

    public static IReadOnlyList<ReportBalanceBucket> AgingOf(IReadOnlyCollection<ReportBalance> balances)
    {
        ArgumentNullException.ThrowIfNull(balances);

        return Enum.GetValues<ReportBalanceAge>()
            .Select(age =>
            {
                var rows = balances.Where(b => AgeOf(b.DaysOverdue) == age).ToList();
                return new ReportBalanceBucket(age, ReportMath.Money(rows.Sum(b => b.Amount)), rows.Count, rows.Count == 1 ? rows[0].GuestName : null);
            })
            .ToList();
    }
}
