using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Users.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class OwnerAccountingService : IOwnerBookingNetService
{
    private sealed record NetBooking(
        Guid Id, Guid PropertyId, string Code, DateTime CheckIn, DateTime CheckOut, BookingSource Source, string Currency,
        string PropertyName, string? PropertyShortCode, IReadOnlyList<Guid> Payments);

    public async Task<OwnerBookingNet?> GetAsync(Guid orgId, Guid bookingId, CancellationToken ct = default)
    {
        var booking = (await NetBookingsAsync(orgId, b => b.Id == bookingId, ct)).SingleOrDefault();
        if (booking is null)
            return null;

        var period = Period.Of(DateOnly.FromDateTime(booking.CheckOut));
        var hasOwners = await db.PropertyOwnerships.AsNoTracking().AnyAsync(o => o.OrgId == orgId && o.PropertyId == booking.PropertyId, ct);
        if (!hasOwners)
            return new OwnerBookingNet(booking.Id, false, OwnerNetStatus.Estimate, booking.Currency, period.Year, period.Month, [], 0m, []);

        var (shares, issues, entries) = await SharesAsync(orgId, period, booking.PropertyId, [booking], null, ct);
        var owners = new List<OwnerNetShare>();
        foreach (var share in shares.GetValueOrDefault(booking.Id) ?? [])
            owners.Add(share with { Withholding = await WithholdingOfShareAsync(orgId, share, booking, entries, ct) });
        var status = owners.Count > 0 && owners.All(o => o.Status == OwnerNetStatus.Final) ? OwnerNetStatus.Final : OwnerNetStatus.Estimate;
        return new OwnerBookingNet(
            booking.Id, true, status, booking.Currency, period.Year, period.Month, owners, owners.Sum(o => o.Net),
            issues.Where(i => i.SourceId == booking.Id || i.SourceId is null || booking.Payments.Contains(i.SourceId.Value))
                .Select(i => i.Code).Distinct().ToList());
    }

    public async Task<IReadOnlyList<OwnerPortalBookingRow>> ListForOwnerAsync(
        Guid orgId, Guid ownerId, IReadOnlyCollection<Guid> propertyIds, DateOnly from, DateOnly to, OwnerPortalCountBy countBy, CancellationToken ct = default)
    {
        var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var ids = propertyIds.ToList();
        var bookings = await NetBookingsAsync(orgId, countBy switch
        {
            OwnerPortalCountBy.Arrival => b => ids.Contains(b.PropertyId) && b.CheckInDate >= start && b.CheckInDate < end,
            OwnerPortalCountBy.Nights => b => ids.Contains(b.PropertyId) && b.CheckInDate < end && b.CheckOutDate > start,
            _ => b => ids.Contains(b.PropertyId) && b.CheckOutDate >= start && b.CheckOutDate < end,
        }, ct);

        var rows = new List<OwnerPortalBookingRow>();
        foreach (var group in bookings.GroupBy(b => (b.PropertyId, Period: Period.Of(DateOnly.FromDateTime(b.CheckOut)))))
        {
            var (shares, _, _) = await SharesAsync(orgId, group.Key.Period, group.Key.PropertyId, group.ToList(), ownerId, ct);
            foreach (var booking in group)
            {
                if (shares.GetValueOrDefault(booking.Id)?.SingleOrDefault(s => s.OwnerId == ownerId) is not { } share)
                    continue;
                decimal Line(OwnerNetLineKind kind) => share.Lines.Single(l => l.Kind == kind).Amount;
                var arrival = DateOnly.FromDateTime(booking.CheckIn);
                var departure = DateOnly.FromDateTime(booking.CheckOut);
                rows.Add(new OwnerPortalBookingRow(
                    BookingCodes.Format(booking.Code), booking.PropertyId, booking.PropertyName, booking.PropertyShortCode, arrival, departure,
                    departure.DayNumber - arrival.DayNumber, OwnerBookingNetRules.NightsWithin(arrival, departure, from, to), ChannelOf(booking.Source),
                    share.Currency, Line(OwnerNetLineKind.Stay), Line(OwnerNetLineKind.ChannelCommission), Line(OwnerNetLineKind.AgencyCommission),
                    Line(OwnerNetLineKind.Costs), share.Net, share.Status));
            }
        }

        return rows.OrderBy(r => r.Departure).ThenBy(r => r.BookingRef, StringComparer.Ordinal).ToList();
    }

    public async Task<OwnerNetShare?> GetForOwnerAsync(
        Guid orgId, Guid ownerId, IReadOnlyCollection<Guid> propertyIds, string bookingRef, CancellationToken ct = default)
    {
        if (!BookingCodes.TryNormalize(bookingRef, out var code))
            return null;
        var ids = propertyIds.ToList();
        var booking = (await NetBookingsAsync(orgId, b => b.BookingCode == code && ids.Contains(b.PropertyId), ct)).SingleOrDefault();
        if (booking is null)
            return null;
        var (shares, _, _) = await SharesAsync(orgId, Period.Of(DateOnly.FromDateTime(booking.CheckOut)), booking.PropertyId, [booking], ownerId, ct);
        return shares.GetValueOrDefault(booking.Id)?.SingleOrDefault(s => s.OwnerId == ownerId);
    }

    public async Task<OwnerNetWithholding?> GetWithholdingForOwnerAsync(
        Guid orgId, Guid ownerId, IReadOnlyCollection<Guid> propertyIds, string bookingRef, CancellationToken ct = default)
    {
        if (!BookingCodes.TryNormalize(bookingRef, out var code))
            return null;
        var ids = propertyIds.ToList();
        var booking = (await NetBookingsAsync(orgId, b => b.BookingCode == code && ids.Contains(b.PropertyId), ct)).SingleOrDefault();
        return booking is null ? null : await WithholdingOfAsync(orgId, ownerId, booking, ct);
    }

    private async Task<OwnerFiscalResolution?> FiscalOfAsync(Guid orgId, Guid ownerId, NetBooking booking, CancellationToken ct)
    {
        try
        {
            return await fiscal.ResolveAsync(orgId, ownerId, DateOnly.FromDateTime(booking.CheckOut), ct);
        }
        catch (Casazen.Core.Exceptions.DomainRuleException)
        {
            return null;
        }
    }

    // The same judgement of the transfer, so the booking and the payment slip never say two different withholdings.
    private async Task<OwnerNetWithholding?> WithholdingOfShareAsync(
        Guid orgId, OwnerNetShare share, NetBooking booking, IReadOnlyCollection<OwnerLedgerEntry> entries, CancellationToken ct)
    {
        if (await FiscalOfAsync(orgId, share.OwnerId, booking, ct) is not { } resolution)
            return null;

        var general = GeneralWithholding(resolution, booking);
        if (!general.Applies || payoutFacts is null)
            return general;

        PayoutStayFact? stay;
        WithholdingDecision decision;
        try
        {
            stay = await payoutFacts.JudgeStayAsync(
                orgId, share.OwnerId, booking.Id, entries.Where(e => e.PropertyOwnerId == share.OwnerId).ToList(),
                DateOnly.FromDateTime(booking.CheckOut), resolution.Parameters, resolution.Profile, ct);
            if (stay is null || stay.Collection == PayoutStayReasons.PaymentNotRecorded)
                return general;
            if (stay.WithheldByPortal)
                return general with { WithheldByPortal = true };
            decision = PayoutFactRules.Decide(resolution.Parameters, [stay]);
        }
        catch (Casazen.Core.Exceptions.DomainRuleException)
        {
            return general;
        }

        if (decision.Decision != TaxDecision.Applicable)
            return new OwnerNetWithholding(false, null, false);
        var told = general with { RatePercent = decision.RatePercent, WithheldByPortal = false };
        return StayCurrency.Normalize(share.Currency) == StayCurrency.Euro
            ? told with { BaseAmount = decision.GrossBase, Amount = decision.Amount, NetAfter = share.Net - decision.Amount }
            : told;
    }

    private async Task<OwnerNetWithholding?> WithholdingOfAsync(Guid orgId, Guid ownerId, NetBooking booking, CancellationToken ct) =>
        await FiscalOfAsync(orgId, ownerId, booking, ct) is { } resolution ? GeneralWithholding(resolution, booking) : null;

    private OwnerNetWithholding GeneralWithholding(OwnerFiscalResolution resolution, NetBooking booking)
    {
        var rule = resolution.Parameters;
        if (!rule.WithholdingApplies)
            return new OwnerNetWithholding(false, null, false);
        var portals = PayoutFactRules.PortalsOf(rule.PortalsWithholding ?? accountingOptions?.Value.ItalianShortLetRule.PortalsWithholding);
        return new OwnerNetWithholding(true, rule.WithholdingRatePercent, portals.Contains(booking.Source));
    }

    private async Task<List<NetBooking>> NetBookingsAsync(
        Guid orgId, System.Linq.Expressions.Expression<Func<Booking, bool>> filter, CancellationToken ct) =>
        await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId)
            .Where(filter)
            .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
            .Select(b => new NetBooking(
                b.Id, b.PropertyId, b.BookingCode, b.CheckInDate, b.CheckOutDate, b.Source, b.Property.Currency, b.Property.Name, b.Property.ShortCode,
                b.Payments.Select(p => p.Id).ToList()))
            .ToListAsync(ct);

    // The same planner as the monthly statement, read for one property: an owner whose month is published or closed reads what was posted.
    private async Task<(Dictionary<Guid, List<OwnerNetShare>> Shares, IReadOnlyList<OwnerReadinessIssue> Issues, IReadOnlyList<OwnerLedgerEntry> Entries)> SharesAsync(
        Guid orgId, Period period, Guid propertyId, IReadOnlyList<NetBooking> bookings, Guid? onlyOwner, CancellationToken ct)
    {
        var bookingIds = bookings.Select(b => b.Id).ToList();
        var cleanings = await db.ServiceRequests.AsNoTracking()
            .Where(r => r.OrgId == orgId && r.BookingId != null && bookingIds.Contains(r.BookingId.Value))
            .Select(r => new { r.Id, BookingId = r.BookingId!.Value })
            .ToListAsync(ct);
        var sourceToBooking = new Dictionary<(OwnerLedgerSourceType, Guid), Guid>();
        foreach (var booking in bookings)
        {
            sourceToBooking[(OwnerLedgerSourceType.Booking, booking.Id)] = booking.Id;
            sourceToBooking[(OwnerLedgerSourceType.MandateFlatFee, booking.Id)] = booking.Id;
            foreach (var payment in booking.Payments)
                sourceToBooking[(OwnerLedgerSourceType.Payment, payment)] = booking.Id;
        }
        foreach (var cleaning in cleanings)
            sourceToBooking[(OwnerLedgerSourceType.CleaningRequest, cleaning.Id)] = cleaning.BookingId;
        var handCosts = await db.OwnerCharges.AsNoTracking()
            .Where(c => c.OrgId == orgId && c.BookingId != null && bookingIds.Contains(c.BookingId.Value) && c.Status != OwnerChargeStatus.Cancelled)
            .ToListAsync(ct);
        foreach (var cost in handCosts)
            sourceToBooking[(OwnerLedgerSourceType.OwnerCharge, cost.Id)] = cost.BookingId!.Value;
        var authors = await UserShortNames.OfAsync(db, handCosts.Select(c => c.CreatedByUserId), ct);

        var final = (await db.OwnerStatementVersions.AsNoTracking()
                .Where(v => v.OrgId == orgId && v.PeriodYear == period.Year && v.PeriodMonth == period.Month && v.PublishedAt != null)
                .Select(v => v.PropertyOwnerId)
                .ToListAsync(ct))
            .Concat(await db.OwnerClosePeriods.AsNoTracking()
                .Where(p => p.OrgId == orgId && p.PeriodYear == period.Year && p.PeriodMonth == period.Month && p.Status == OwnerClosePeriodStatus.Closed)
                .Select(p => p.PropertyOwnerId)
                .ToListAsync(ct))
            .ToHashSet();

        var posted = final.Count == 0
            ? []
            : await db.OwnerLedgerEntries.AsNoTracking()
                .Where(e => e.OrgId == orgId && e.PropertyId == propertyId && e.PeriodYear == period.Year && e.PeriodMonth == period.Month
                    && final.Contains(e.PropertyOwnerId))
                .ToListAsync(ct);
        var plan = await PlanAsync(orgId, period, ct, onlyPropertyId: propertyId);
        var entries = posted.Select(e => (Entry: e, Status: OwnerNetStatus.Final))
            .Concat(plan.Entries.Where(e => e.PropertyId == propertyId && !final.Contains(e.PropertyOwnerId)).Select(e => (Entry: e, Status: OwnerNetStatus.Estimate)))
            .Where(e => onlyOwner is null || e.Entry.PropertyOwnerId == onlyOwner)
            .Where(e => e.Entry.SourceId is { } id && sourceToBooking.ContainsKey((e.Entry.SourceType, id)))
            .ToList();

        var agencyRules = await AgencyRulesAsync(orgId, propertyId, entries.Select(e => e.Entry).ToList(), ct);
        var ownerIds = entries.Select(e => e.Entry.PropertyOwnerId).Distinct().ToList();
        var names = await OwnerNamesAsync(orgId, ownerIds, ct);

        var shares = entries
            .GroupBy(e => (Booking: sourceToBooking[(e.Entry.SourceType, e.Entry.SourceId!.Value)], Owner: e.Entry.PropertyOwnerId, e.Entry.StatementCurrency, e.Status))
            .Select(g =>
            {
                var lines = OwnerBookingNetRules.Cascade(g.Select(e => (e.Entry.EntryType, e.Entry.Amount)));
                return (g.Key.Booking, Share: new OwnerNetShare(
                    g.Key.Owner, names.GetValueOrDefault(g.Key.Owner) ?? string.Empty, g.Max(e => e.Entry.SharePercent), g.Key.StatementCurrency,
                    g.Key.Status, lines, OwnerBookingNetRules.NetOf(lines),
                    HandCostsOf(handCosts.Where(c => c.BookingId == g.Key.Booking && (c.PropertyOwnerId == null || c.PropertyOwnerId == g.Key.Owner)),
                        g.Select(e => e.Entry), authors))
                {
                    AgencyRule = agencyRules(g.Select(e => e.Entry), bookings.Single(b => b.Id == g.Key.Booking)),
                    Costs = OwnerBookingNetRules.CostsOf(g.Select(e => e.Entry)),
                });
            })
            .GroupBy(s => s.Booking)
            .ToDictionary(g => g.Key, g => g.Select(s => s.Share).OrderBy(s => s.OwnerName, StringComparer.Ordinal).ToList());
        return (shares, plan.Issues, entries.Select(e => e.Entry).ToList());
    }

    private async Task<Func<IEnumerable<OwnerLedgerEntry>, NetBooking, OwnerNetAgencyRule?>> AgencyRulesAsync(
        Guid orgId, Guid propertyId, IReadOnlyCollection<OwnerLedgerEntry> entries, CancellationToken ct)
    {
        var ownerIds = entries.Select(e => e.PropertyOwnerId).Distinct().ToList();
        var settlement = (await db.PropertySettlementRules.AsNoTracking().Where(r => r.OrgId == orgId && r.PropertyId == propertyId).ToListAsync(ct))
            .ToDictionary(r => SettlementRuleVersionPrefix + r.Id.ToString("D"));
        var mandates = await db.OwnerMandates.AsNoTracking().Where(m => m.OrgId == orgId && ownerIds.Contains(m.PropertyOwnerId)).ToListAsync(ct);
        var ownerships = await db.PropertyOwnerships.AsNoTracking()
            .Where(o => o.OrgId == orgId && o.PropertyId == propertyId).Select(o => new { o.Id, o.PropertyOwnerId }).ToListAsync(ct);

        return (shareEntries, booking) =>
        {
            if (shareEntries.FirstOrDefault(e => e.EntryType == OwnerLedgerEntryType.AgencyCommission) is not { } commission)
                return null;
            if (commission.RuleVersion is { } version && settlement.TryGetValue(version, out var rule))
                return new OwnerNetAgencyRule(rule.ManagerPercent, rule.DeductChannelCommission, rule.PercentBase == ManagerPercentBase.StayAndFinalCleaning);
            var ownership = ownerships.FirstOrDefault(o => o.PropertyOwnerId == commission.PropertyOwnerId)?.Id;
            var mandate = mandates.FirstOrDefault(m => m.Id == commission.SourceDocumentId)
                ?? OwnerMandateRules.InForce(mandates, commission.PropertyOwnerId, ownership, DateOnly.FromDateTime(booking.CheckOut));
            return mandate is null
                ? null
                : new OwnerNetAgencyRule(mandate.CommissionPercent, false, mandate.CommissionBase == CommissionBase.GrossExclTouristTax);
        };
    }

    private static List<OwnerNetAdjustment> HandCostsOf(
        IEnumerable<OwnerCharge> costs, IEnumerable<OwnerLedgerEntry> entries, IReadOnlyDictionary<string, string> authors)
    {
        var posted = entries
            .Where(e => e.SourceType == OwnerLedgerSourceType.OwnerCharge && e.SourceId is not null)
            .GroupBy(e => e.SourceId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount));
        return costs
            .OrderBy(c => c.CreatedAt)
            .Select(c => posted.TryGetValue(c.Id, out var amount)
                ? new OwnerNetAdjustment(c.Id, c.Description, amount, c.Status, true, AuthorOf(c), c.CreatedAt)
                : new OwnerNetAdjustment(c.Id, c.Description, -c.Amount, c.Status, false, AuthorOf(c), c.CreatedAt))
            .ToList();

        string? AuthorOf(OwnerCharge cost) => cost.CreatedByUserId is { } id ? authors.GetValueOrDefault(id) : null;
    }

    private static OwnerPortalChannel ChannelOf(BookingSource source) => source switch
    {
        BookingSource.Airbnb => OwnerPortalChannel.Airbnb,
        BookingSource.BookingCom => OwnerPortalChannel.BookingCom,
        BookingSource.Direct or BookingSource.Manual or BookingSource.Local => OwnerPortalChannel.Direct,
        _ => OwnerPortalChannel.Other,
    };
}
