using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;

namespace Casazen.Core.Owners.Services;

public sealed record OwnerMonthlyBookingFacts(
    Guid BookingId, Guid PropertyId, string BookingRef, DateOnly Arrival, DateOnly Departure, OwnerPortalChannel Channel);

public sealed record OwnerMonthlyPropertyFacts(Guid PropertyId, string Name, string? ShortCode, int BookedNights, int OwnStayNights, int AvailableNights);

public sealed record OwnerMonthlyStatementInput(
    Guid OwnerId,
    string OwnerName,
    int Year,
    int Month,
    OwnerNetStatus Status,
    OwnerStatementAudience Audience,
    IReadOnlyList<OwnerLedgerEntry> Entries,
    IReadOnlyDictionary<Guid, OwnerMonthlyBookingFacts> BookingOfEntry,
    IReadOnlyList<OwnerMonthlyPropertyFacts> Properties,
    IReadOnlyList<OwnerPortalOwnStay> OwnStays,
    IReadOnlyList<OwnerMonthlyTransfer> Transfers,
    bool OwnerLevelVisible = true);

public static class OwnerMonthlyStatementRules
{
    public const int MaxScheduleDays = 366;

    public const string ScheduleInvalid = "owner_payout_schedule_invalid";

    public const string ScheduleInvalidMessageKey = "OwnerPayoutScheduleInvalid";

    // The transfers and their withholding are the «saldo», shown apart: they never enter the net of the month.
    private static readonly OwnerLedgerEntryType[] TransferTypes =
        [OwnerLedgerEntryType.OwnerPayment, OwnerLedgerEntryType.Withholding, OwnerLedgerEntryType.AgencyPayment];

    public static (int Year, int Month) ParsePeriod(string? period)
    {
        if (period is { Length: 7 } && period[4] == '-'
            && int.TryParse(period.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            && int.TryParse(period.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            && year is >= 2000 and <= 2100 && month is >= 1 and <= 12)
        {
            return (year, month);
        }

        throw new DomainRuleException(OwnerAccountingErrors.PeriodInvalid, "OwnerPeriodInvalid");
    }

    public static OwnerTransferState TransferStateOf(WireBatchStatus? batch) => batch switch
    {
        WireBatchStatus.Generated => OwnerTransferState.Scheduled,
        WireBatchStatus.Downloaded => OwnerTransferState.Sent,
        WireBatchStatus.Paid => OwnerTransferState.Paid,
        _ => OwnerTransferState.Recorded,
    };

    public static decimal Occupancy(int booked, int available) => available <= 0 ? 0m : Math.Round((decimal)booked / available, 4);

    public static OwnerMonthlyLineKind KindOf(OwnerLedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return (entry.EntryType, entry.SourceType) switch
        {
            (OwnerLedgerEntryType.Correction, _) => OwnerMonthlyLineKind.Correction,
            (OwnerLedgerEntryType.AgencyVat, _) => OwnerMonthlyLineKind.AgencyVat,
            (_, OwnerLedgerSourceType.InterventionRequest) => OwnerMonthlyLineKind.Intervention,
            (_, OwnerLedgerSourceType.CleaningRequest) => OwnerMonthlyLineKind.Cleaning,
            (_, OwnerLedgerSourceType.MandateFlatFee) => OwnerMonthlyLineKind.FlatFee,
            (OwnerLedgerEntryType.OwnerExpense, _) => OwnerMonthlyLineKind.Expense,
            (OwnerLedgerEntryType.OwnerCharge, _) => OwnerMonthlyLineKind.Charge,
            _ => OwnerMonthlyLineKind.Other,
        };
    }

    // A line reversed inside the same month and its reversal cancel out; a reversal of an earlier month stays, so the month adds up to its ledger.
    public static IReadOnlyList<OwnerLedgerEntry> Netted(IReadOnlyList<OwnerLedgerEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var ids = entries.Select(e => e.Id).ToHashSet();
        var reversedHere = entries.Where(e => e.ReversesEntryId is { } original && ids.Contains(original)).Select(e => e.ReversesEntryId!.Value).ToHashSet();
        return entries
            .Where(e => !reversedHere.Contains(e.Id) && !(e.ReversesEntryId is { } original && reversedHere.Contains(original)))
            .ToList();
    }

    public static OwnerMonthlyStatement Build(OwnerMonthlyStatementInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var visible = input.Properties.Select(p => p.PropertyId).ToHashSet();
        var counted = Netted(input.Entries)
            .Where(e => OwnerLedgerBalance.Counts(e.EntryType) && !TransferTypes.Contains(e.EntryType))
            .ToList();

        var bookingEntries = new List<(OwnerLedgerEntry Entry, OwnerMonthlyBookingFacts Booking)>();
        var lineEntries = new List<OwnerLedgerEntry>();
        foreach (var entry in counted)
        {
            if (input.BookingOfEntry.TryGetValue(entry.Id, out var booking))
            {
                if (visible.Contains(booking.PropertyId))
                    bookingEntries.Add((entry, booking));
            }
            else if (entry.PropertyId is { } property ? visible.Contains(property) : input.OwnerLevelVisible)
            {
                lineEntries.Add(entry);
            }
        }

        var bookings = bookingEntries
            .GroupBy(e => (e.Booking.BookingId, e.Entry.StatementCurrency))
            .Select(g =>
            {
                var facts = g.First().Booking;
                var lines = OwnerBookingNetRules.Cascade(g.Select(e => (e.Entry.EntryType, e.Entry.Amount)));
                decimal Line(OwnerNetLineKind kind) => lines.Single(l => l.Kind == kind).Amount;
                return (facts.PropertyId, Row: new OwnerMonthlyBooking(
                    facts.BookingRef, facts.Arrival, facts.Departure, facts.Departure.DayNumber - facts.Arrival.DayNumber, facts.Channel,
                    g.Key.StatementCurrency, Line(OwnerNetLineKind.Stay), Line(OwnerNetLineKind.ChannelCommission), Line(OwnerNetLineKind.AgencyCommission),
                    Line(OwnerNetLineKind.Costs), OwnerBookingNetRules.NetOf(lines)));
            })
            .ToList();

        var lineRows = lineEntries
            .Select(e => (e.PropertyId, Row: LineOf(e, input.Audience)))
            .ToList();

        var properties = input.Properties
            .OrderBy(p => p.Name, StringComparer.CurrentCulture)
            .ThenBy(p => p.PropertyId)
            .Select(p =>
            {
                var own = bookings.Where(b => b.PropertyId == p.PropertyId).Select(b => b.Row)
                    .OrderBy(b => b.Departure).ThenBy(b => b.BookingRef, StringComparer.Ordinal).ToList();
                var expenses = lineRows.Where(l => l.PropertyId == p.PropertyId).Select(l => l.Row).OrderBy(l => l.Date).ThenBy(l => l.Kind).ToList();
                return new OwnerMonthlyProperty(
                    p.PropertyId, p.Name, string.IsNullOrWhiteSpace(p.ShortCode) ? null : p.ShortCode,
                    new OwnerMonthlyNights(p.BookedNights, p.OwnStayNights, p.AvailableNights, Occupancy(p.BookedNights, p.AvailableNights)),
                    own, expenses, PropertyTotalsOf(own, expenses));
            })
            .ToList();

        var ownerLines = lineRows.Where(l => l.PropertyId is null).Select(l => l.Row).OrderBy(l => l.Date).ThenBy(l => l.Kind).ToList();
        var transfers = (input.OwnerLevelVisible ? input.Transfers : []).OrderBy(t => t.PaidOn).ThenBy(t => t.PayoutId).ToList();
        var booked = input.Properties.Sum(p => p.BookedNights);
        var available = input.Properties.Sum(p => p.AvailableNights);

        return new OwnerMonthlyStatement(
            input.OwnerId,
            input.OwnerName,
            input.Year,
            input.Month,
            input.Status,
            new OwnerMonthlyNights(booked, input.Properties.Sum(p => p.OwnStayNights), available, Occupancy(booked, available)),
            properties,
            input.OwnStays.Where(s => visible.Contains(s.PropertyId)).OrderBy(s => s.Arrival).ThenBy(s => s.StayId).ToList(),
            ownerLines,
            TotalsOf(properties, ownerLines, transfers),
            transfers,
            transfers.GroupBy(t => t.Currency, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new OwnerMonthlyAmount(g.Key, g.Sum(t => t.Net)))
                .ToList());
    }

    // The owner reads its own statement without the reasons of the corrections, which are notes of the agency.
    private static OwnerMonthlyLine LineOf(OwnerLedgerEntry entry, OwnerStatementAudience audience)
    {
        var kind = KindOf(entry);
        var hidden = audience == OwnerStatementAudience.Owner && kind == OwnerMonthlyLineKind.Correction;
        return new OwnerMonthlyLine(
            entry.ServiceDate, kind, entry.StatementCurrency, entry.Amount, hidden ? null : entry.SourceReference, hidden ? null : entry.Description);
    }

    private static List<OwnerMonthlyPropertyTotals> PropertyTotalsOf(IReadOnlyList<OwnerMonthlyBooking> bookings, IReadOnlyList<OwnerMonthlyLine> expenses) =>
        bookings.Select(b => b.Currency).Concat(expenses.Select(e => e.Currency))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(currency =>
            {
                var rows = bookings.Where(b => b.Currency == currency).ToList();
                var spent = expenses.Where(e => e.Currency == currency).Sum(e => e.Amount);
                return new OwnerMonthlyPropertyTotals(
                    currency, rows.Sum(b => b.Stay), rows.Sum(b => b.ChannelCommission), rows.Sum(b => b.AgencyCommission), rows.Sum(b => b.Costs), spent,
                    rows.Sum(b => b.Net) + spent);
            })
            .ToList();

    private static List<OwnerMonthlyTotals> TotalsOf(
        IReadOnlyList<OwnerMonthlyProperty> properties, IReadOnlyList<OwnerMonthlyLine> ownerLines, IReadOnlyList<OwnerMonthlyTransfer> transfers)
    {
        var totals = properties.SelectMany(p => p.Totals).ToList();
        return totals.Select(t => t.Currency)
            .Concat(ownerLines.Select(l => l.Currency))
            .Concat(transfers.Select(t => t.Currency))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(currency =>
            {
                var rows = totals.Where(t => t.Currency == currency).ToList();
                var adjustments = ownerLines.Where(l => l.Currency == currency).Sum(l => l.Amount);
                return new OwnerMonthlyTotals(
                    currency, rows.Sum(t => t.Stay), rows.Sum(t => t.ChannelCommission), rows.Sum(t => t.AgencyCommission), rows.Sum(t => t.Costs),
                    rows.Sum(t => t.Expenses), adjustments, rows.Sum(t => t.OwnerNet) + adjustments,
                    transfers.Where(t => t.Currency == currency).Sum(t => t.Withholding));
            })
            .ToList();
    }
}
