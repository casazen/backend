using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services.ICal;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class SupplierCalendarExportService(
    AppDbContext db, ISupplierServiceRequestReader requests, TimeProvider clock)
{
    public async Task<string?> RotateAsync(Guid orgId, CancellationToken ct)
    {
        var supplier = await db.SupplierProfiles.SingleOrDefaultAsync(p => p.OrgId == orgId, ct);
        if (supplier is null || supplier.Status == SupplierStatus.Suspended)
            return null;

        var token = SupplierInviteTokens.Generate();
        supplier.IcalExportTokenHash = SupplierInviteTokens.Hash(token);
        supplier.IcalExportReadAt = null;
        await db.SaveChangesAsync(ct);
        return token;
    }

    public async Task RevokeAsync(Guid orgId, CancellationToken ct)
    {
        var supplier = await db.SupplierProfiles.SingleOrDefaultAsync(p => p.OrgId == orgId, ct);
        if (supplier?.IcalExportTokenHash is null)
            return;

        supplier.IcalExportTokenHash = null;
        supplier.IcalExportReadAt = null;
        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> ReadAsync(string? secret, string busy, CancellationToken ct)
    {
        if (!SupplierInviteTokens.TryNormalize(secret, out var token))
            return null;

        var hash = SupplierInviteTokens.Hash(token);
        var supplier = await db.SupplierProfiles
            .Where(p => p.IcalExportTokenHash == hash && p.Status != SupplierStatus.Suspended)
            .Select(p => (Guid?)p.OrgId).SingleOrDefaultAsync(ct);
        if (supplier is not { } orgId)
            return null;

        var today = clock.TodayInRomeAsDateOnly();
        var jobs = await requests.ListForAgendaAsync(
            orgId, today.AddDays(-1), today.AddDays(SupplierAgendaLimits.MaxHorizonDays), ct);
        var guestOrders = await SupplierAgendaService.GuestAppointmentsAsync(db, orgId, today.AddDays(-1),
            today.AddDays(SupplierAgendaLimits.MaxHorizonDays), clock.GetUtcNow().UtcDateTime, ct);
        var guestJobs = guestOrders.Select(o => new SupplierAgendaRequest(o.Id, RomeCalendar.DateInRome(o.Start),
            o.Confirmed ? ServiceRequestStatus.PresoInCarico : ServiceRequestStatus.Richiesto, string.Empty, o.Start, o.End));
        var calendar = Write(orgId, jobs.Concat(guestJobs), busy);
        await AddLocalBlocksAsync(calendar, orgId, today.AddDays(-1), today.AddDays(SupplierAgendaLimits.MaxHorizonDays), busy, ct);
        var feed = new CalendarSerializer().SerializeToString(calendar)!;

        // A rotation during generation must never count as a read of the replacement link.
        var current = db.SupplierProfiles.Where(p => p.OrgId == orgId && p.IcalExportTokenHash == hash && p.Status != SupplierStatus.Suspended);
        var readAt = clock.GetUtcNow().UtcDateTime;
        if (db.Database.IsRelational())
        {
            var recorded = await current.ExecuteUpdateAsync(s => s.SetProperty(p => p.IcalExportReadAt, readAt), ct);
            return recorded == 1 ? feed : null;
        }

        if (await current.SingleOrDefaultAsync(ct) is not { } profile) return null;
        profile.IcalExportReadAt = readAt;
        await db.SaveChangesAsync(ct);
        return feed;
    }

    // Stable across rotations, different for two suppliers sharing a family or team calendar.
    internal static string UidSuffix(Guid orgId) => $"@{SupplierInviteTokens.Hash(orgId.ToString("N"))[..20]}.supplier.casazen";

    private static Ical.Net.Calendar Write(Guid orgId, IEnumerable<SupplierAgendaRequest> jobs, string busy)
    {
        var suffix = UidSuffix(orgId);
        var calendar = new Ical.Net.Calendar { ProductId = ICalFeedWriter.ProductId, Method = "PUBLISH" };
        foreach (var job in jobs.Where(j => ServiceRequestStateMachine.IsOpenJob(j.Status)))
        {
            var item = new CalendarEvent
            {
                Uid = SupplierInviteTokens.Hash(job.Id.ToString("N"))[..32] + suffix,
                Summary = $"CasaZen · {busy}",
            };
            if (job is { StartUtc: { } start, EndUtc: { } end })
            {
                item.Start = new CalDateTime(start, "UTC");
                item.End = new CalDateTime(end, "UTC");
            }
            else
            {
                item.Start = DateValue(job.Date);
                item.End = DateValue(job.Date.AddDays(1));
            }
            calendar.Events.Add(item);
        }

        return calendar;
    }

    private async Task AddLocalBlocksAsync(Ical.Net.Calendar calendar, Guid orgId, DateOnly from, DateOnly to,
        string busy, CancellationToken ct)
    {
        var suffix = UidSuffix(orgId);
        void Add(string kind, Guid id, CalDateTime start, CalDateTime end) =>
            calendar.Events.Add(new CalendarEvent
            {
                Uid = SupplierInviteTokens.Hash($"{kind}-{id:N}")[..32] + suffix,
                Summary = $"CasaZen · {busy}",
                Start = start,
                End = end,
            });

        var startUtc = RomeCalendar.StartOfDayUtc(from);
        var endUtc = RomeCalendar.StartOfDayUtc(to.AddDays(1));
        var blocks = await SupplierAgendaService.ManualWindowsOf(db, orgId)
            .Where(w => w.Kind == SupplierBusyWindowKind.Block && w.EndUtc > startUtc && w.StartUtc < endUtc)
            .Select(w => new { w.Id, w.StartUtc, w.EndUtc }).ToListAsync(ct);
        foreach (var block in blocks)
            Add("block", block.Id, new CalDateTime(block.StartUtc, "UTC"), new CalDateTime(block.EndUtc, "UTC"));

        var holidays = await SupplierAgendaService.TimeOffOf(db, orgId)
            .Where(t => t.ToDate >= from && t.FromDate <= to)
            .Select(t => new { t.Id, t.FromDate, t.ToDate }).ToListAsync(ct);
        foreach (var holiday in holidays)
            Add("off", holiday.Id, DateValue(holiday.FromDate), DateValue(holiday.ToDate.AddDays(1)));

        var closed = await db.SupplierAvailability
            .Where(d => d.OrgId == orgId && !d.Available && d.Source == SupplierAvailabilitySource.Manual &&
                d.Date >= from && d.Date <= to)
            .Select(d => new { d.Id, d.Date }).ToListAsync(ct);
        foreach (var day in closed)
            Add("closed", day.Id, DateValue(day.Date), DateValue(day.Date.AddDays(1)));
    }

    private static CalDateTime DateValue(DateOnly date) => new(date.Year, date.Month, date.Day) { HasTime = false };
}
