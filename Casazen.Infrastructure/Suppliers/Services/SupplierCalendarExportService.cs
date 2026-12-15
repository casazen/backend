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
        await db.SaveChangesAsync(ct);
        return token;
    }

    public async Task RevokeAsync(Guid orgId, CancellationToken ct)
    {
        var supplier = await db.SupplierProfiles.SingleOrDefaultAsync(p => p.OrgId == orgId, ct);
        if (supplier?.IcalExportTokenHash is null)
            return;

        supplier.IcalExportTokenHash = null;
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
        return Write(orgId, jobs.Concat(guestJobs), busy);
    }

    // Stable across rotations, different for two suppliers sharing a family or team calendar.
    internal static string UidSuffix(Guid orgId) => $"@{SupplierInviteTokens.Hash(orgId.ToString("N"))[..20]}.supplier.casazen";

    internal static string Write(Guid orgId, IEnumerable<SupplierAgendaRequest> jobs, string busy)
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

        return new CalendarSerializer().SerializeToString(calendar)!;
    }

    private static CalDateTime DateValue(DateOnly date) => new(date.Year, date.Month, date.Day) { HasTime = false };
}
