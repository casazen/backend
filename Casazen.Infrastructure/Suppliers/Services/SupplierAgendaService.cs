using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Users.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The supplier's agenda (SP-03, <c>api/supplier/availability/*</c> and <c>api/supplier/calendar</c>) on
/// <see cref="SupplierWorkingHours"/>, <see cref="SupplierTimeOff"/>, <see cref="SupplierBusyWindow"/> and
/// <see cref="SupplierSettings"/>, and the bridge between those rows and the slot planner
/// (<see cref="SupplierSlotPlanner"/>).
/// </summary>
/// <remarks>
/// <para><b>Tenancy.</b> The tables are keyed by the supplier org and are <b>not</b> tenant-filtered (the TN-2 allow-list says
/// why: a supplier-only account has no <c>User.OrgId</c>). Every read and write here goes through one of
/// <see cref="HoursOf"/>, <see cref="TimeOffOf"/>, <see cref="WindowsOf"/> and <see cref="SettingsOf"/>, which carry the
/// explicit <c>OrgId</c> predicate; the only other statements are inserts of rows that have their <c>OrgId</c> set. An
/// architecture test (<c>SupplierAgendaTenancyTests</c>) forbids any other code from using the tables.</para>
/// <para><b>Serialization.</b> Every write takes the advisory lock <c>SupplierCalendarSync</c> of the supplier org (the lock
/// of the iCal sync and of the day overrides, <c>CalendarSyncService.AvailabilityLock</c>) and reads the rows after taking
/// it, so the limits are never decided on a stale read and a sync never writes the same rows at once. Outside PostgreSQL
/// (in-memory tests) nothing is locked.</para>
/// <para><b>Time.</b> "Today" is the Europe/Rome day of the injected <see cref="TimeProvider"/>; instants are UTC.</para>
/// </remarks>
public class SupplierAgendaService(
    AppDbContext db,
    ISupplierServiceRequestReader requests,
    IShowcaseHoldReader holds,
    ILogger<SupplierAgendaService> logger,
    TimeProvider? timeProvider = null,
    CalendarSyncService? calendarSync = null) : ISupplierAgendaService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task RefreshForReservationAsync(Guid supplierOrgId, CancellationToken cancellationToken) =>
        calendarSync?.RefreshForReservationAsync(supplierOrgId, cancellationToken) ?? Task.CompletedTask;

    public async Task<SupplierHours> GetHoursAsync(Guid supplierOrgId, CancellationToken cancellationToken = default)
    {
        var rows = await HoursOf(supplierOrgId).AsNoTracking().ToListAsync(cancellationToken);
        var settings = await SettingsOf(supplierOrgId)
            .AsNoTracking()
            .Select(s => new { s.HoursConfiguredAt, s.MaxJobsPerDay })
            .FirstOrDefaultAsync(cancellationToken);
        return new SupplierHours(ToBands(rows), settings?.HoursConfiguredAt, settings?.MaxJobsPerDay ?? SupplierAgendaDefaults.MaxJobsPerDay);
    }

    public async Task<SupplierHours> ReplaceHoursAsync(
        Guid supplierOrgId,
        SupplierHoursInput input,
        CancellationToken cancellationToken = default)
    {
        var bands = SupplierAgendaRules.NormalizeHours(input);

        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var existing = await HoursOf(supplierOrgId).ToListAsync(cancellationToken);
        var wanted = bands.ToDictionary(band => (band.Weekday, band.StartMinute));
        foreach (var row in existing)
        {
            if (wanted.Remove((row.Weekday, row.StartMinute), out var kept))
            {
                row.EndMinute = kept.EndMinute;
                row.Capacity = kept.Capacity;
            }
            else
                db.Remove(row);
        }

        foreach (var band in wanted.Values)
        {
            db.SupplierWorkingHours.Add(new SupplierWorkingHours
            {
                OrgId = supplierOrgId,
                Weekday = band.Weekday,
                StartMinute = band.StartMinute,
                Capacity = band.Capacity,
                EndMinute = band.EndMinute,
            });
        }

        var now = Now();
        var settings = await EnsureSettingsAsync(supplierOrgId, now, cancellationToken);
        settings.MaxJobsPerDay = input.MaxJobsPerDay ?? settings.MaxJobsPerDay;
        settings.HoursConfiguredAt = bands.Count > 0 ? now : null;
        settings.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation("Supplier {OrgId}: working hours replaced ({Bands} bands)", supplierOrgId, bands.Count);
        return new SupplierHours(bands, settings.HoursConfiguredAt, settings.MaxJobsPerDay);
    }

    public async Task<IReadOnlyList<SupplierTimeOff>> ListTimeOffAsync(
        Guid supplierOrgId,
        CancellationToken cancellationToken = default)
    {
        var today = Today();
        return await TimeOffOf(supplierOrgId)
            .AsNoTracking()
            .Where(t => t.ToDate >= today)
            .OrderBy(t => t.FromDate)
            .ThenBy(t => t.ToDate)
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<SupplierTimeOff> AddTimeOffAsync(
        Guid supplierOrgId,
        SupplierTimeOffInput input,
        CancellationToken cancellationToken = default)
    {
        var today = Today();
        var content = SupplierAgendaRules.NormalizeTimeOff(input, today);

        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var open = await TimeOffOf(supplierOrgId).CountAsync(t => t.ToDate >= today, cancellationToken);
        if (open >= SupplierAgendaLimits.MaxTimeOffEntries)
            throw SupplierAgendaErrors.TimeOffLimit();

        var entry = new SupplierTimeOff
        {
            OrgId = supplierOrgId,
            FromDate = content.FromDate,
            ToDate = content.ToDate,
            Reason = content.Reason,
            Label = content.Label,
            CreatedAt = Now(),
        };
        db.SupplierTimeOff.Add(entry);
        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation(
            "Supplier {OrgId}: time off {TimeOffId} added ({Days} days)",
            supplierOrgId, entry.Id, entry.ToDate.DayNumber - entry.FromDate.DayNumber + 1);
        return entry;
    }

    public async Task DeleteTimeOffAsync(Guid supplierOrgId, Guid id, CancellationToken cancellationToken = default)
    {
        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var entry = await TimeOffOf(supplierOrgId).FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
            ?? throw SupplierAgendaErrors.TimeOffMissing(id);
        db.Remove(entry);
        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation("Supplier {OrgId}: time off {TimeOffId} deleted", supplierOrgId, id);
    }

    public async Task<IReadOnlyList<SupplierBusyWindow>> ListBlocksAsync(
        Guid supplierOrgId,
        CancellationToken cancellationToken = default)
    {
        var now = Now();
        return await ManualWindowsOf(supplierOrgId)
            .AsNoTracking()
            .Where(w => w.EndUtc > now)
            .OrderBy(w => w.StartUtc)
            .ThenBy(w => w.EndUtc)
            .ThenBy(w => w.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<SupplierBusyWindow> AddBlockAsync(
        Guid supplierOrgId,
        SupplierBlockInput input,
        CancellationToken cancellationToken = default)
    {
        var now = Now();
        var content = SupplierAgendaRules.NormalizeBlock(input, now);

        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var open = await ManualWindowsOf(supplierOrgId).CountAsync(w => w.EndUtc > now, cancellationToken);
        if (open >= SupplierAgendaLimits.MaxManualWindows)
            throw SupplierAgendaErrors.BlockLimit();

        var window = new SupplierBusyWindow
        {
            OrgId = supplierOrgId,
            StartUtc = content.StartUtc,
            EndUtc = content.EndUtc,
            Kind = content.Kind,
            Source = SupplierBusyWindowSource.Manual,
            Label = content.Label,
            CreatedAt = now,
        };
        db.SupplierBusyWindows.Add(window);
        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation("Supplier {OrgId}: {Kind} {WindowId} added", supplierOrgId, window.Kind, window.Id);
        return window;
    }

    public async Task DeleteBlockAsync(Guid supplierOrgId, Guid id, CancellationToken cancellationToken = default)
    {
        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var window = await ManualWindowsOf(supplierOrgId).FirstOrDefaultAsync(w => w.Id == id, cancellationToken)
            ?? throw SupplierAgendaErrors.BlockMissing(id);
        db.Remove(window);
        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation("Supplier {OrgId}: {Kind} {WindowId} deleted", supplierOrgId, window.Kind, id);
    }

    public async Task<SupplierPlanningRules> GetRulesAsync(Guid supplierOrgId, CancellationToken cancellationToken = default)
    {
        var settings = await SettingsOf(supplierOrgId).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        return settings is null ? SupplierPlanningRules.Default : ToRules(settings);
    }

    public async Task<SupplierPlanningRules> ReplaceRulesAsync(
        Guid supplierOrgId,
        SupplierRulesInput input,
        CancellationToken cancellationToken = default)
    {
        var content = SupplierAgendaRules.NormalizeRules(input);

        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var now = Now();
        var settings = await EnsureSettingsAsync(supplierOrgId, now, cancellationToken);
        settings.BufferMinutes = content.BufferMinutes;
        settings.MaxJobsPerDay = content.MaxJobsPerDay;
        settings.MinNoticeHours = content.MinNoticeHours;
        settings.HorizonDays = content.HorizonDays;
        settings.SlotStepMinutes = content.SlotStepMinutes;
        settings.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation("Supplier {OrgId}: agenda rules replaced", supplierOrgId);
        return ToRules(settings);
    }

    public async Task<SupplierBookingSettings> GetBookingSettingsAsync(
        Guid supplierOrgId,
        CancellationToken cancellationToken = default) =>
        await SettingsOf(supplierOrgId)
            .AsNoTracking()
            .Select(s => new SupplierBookingSettings(s.OnlineBookingEnabled, s.RespondWithinMinutes))
            .FirstOrDefaultAsync(cancellationToken)
        ?? SupplierBookingSettings.Default;

    public async Task<SupplierSettingsView> GetSettingsAsync(Guid supplierOrgId, CancellationToken cancellationToken = default)
    {
        var settings = await SettingsOf(supplierOrgId).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        return settings is null ? SupplierSettingsView.Default : await WithLastChangeAsync(settings, cancellationToken);
    }

    private async Task<SupplierSettingsView> WithLastChangeAsync(SupplierSettings settings, CancellationToken cancellationToken)
    {
        if (settings.SettingsUpdatedAt is not { } at)
            return ToView(settings);
        var names = await UserShortNames.OfAsync(db, [settings.SettingsUpdatedByUserId], cancellationToken);
        var by = settings.SettingsUpdatedByUserId is { } id ? names.GetValueOrDefault(id) : null;
        return ToView(settings) with { LastChange = new SupplierSettingsLastChange(at, by) };
    }

    public async Task<SupplierSettingsView> ReplaceSettingsAsync(
        Guid supplierOrgId,
        SupplierSettingsInput input,
        CancellationToken cancellationToken = default)
    {
        var content = SupplierSettingsRules.Normalize(input);

        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var now = Now();
        var settings = await EnsureSettingsAsync(supplierOrgId, now, cancellationToken);

        settings.AutoAcceptRegulars = content.AutoAcceptRegulars;
        settings.NotifyNewRequests = content.NotifyNewRequests;
        settings.NotifyDayBeforeReminder = content.NotifyDayBeforeReminder;
        settings.NotifyPaymentMarked = content.NotifyPayments;
        settings.RespondWithinMinutes = content.RespondWithinMinutes;
        settings.UpdatedAt = now;
        settings.SettingsUpdatedAt = now;
        settings.SettingsUpdatedByUserId = input.ActorUserId;

        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation("Supplier {OrgId}: settings replaced", supplierOrgId);
        return await WithLastChangeAsync(settings, cancellationToken);
    }

    public async Task SetOnlineBookingEnabledAsync(Guid supplierOrgId, bool enabled, CancellationToken cancellationToken = default)
    {
        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var now = Now();
        SupplierSettings? settings;
        if (enabled)
        {
            settings = await EnsureSettingsAsync(supplierOrgId, now, cancellationToken);
        }
        else
        {
            settings = await SettingsOf(supplierOrgId).FirstOrDefaultAsync(cancellationToken);
            if (settings is null)
                return;
        }

        if (settings.OnlineBookingEnabled == enabled)
            return;

        settings.OnlineBookingEnabled = enabled;
        settings.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation("Supplier {OrgId}: online bookings of the showcase turned {State}", supplierOrgId, enabled ? "on" : "off");
    }

    public async Task<SupplierUrgentSettings> GetUrgentAsync(Guid supplierOrgId, CancellationToken cancellationToken = default) =>
        await SettingsOf(supplierOrgId)
            .AsNoTracking()
            .Select(s => new SupplierUrgentSettings(s.UrgentEnabled, s.UrgentFromMinute, s.UrgentToMinute, s.UrgentSurchargeCents))
            .FirstOrDefaultAsync(cancellationToken)
        ?? SupplierUrgentSettings.Default;

    public async Task<SupplierUrgentSettings> ReplaceUrgentAsync(
        Guid supplierOrgId,
        SupplierUrgentInput input,
        CancellationToken cancellationToken = default)
    {
        var content = SupplierUrgentRules.Normalize(input);

        await using var transaction = await LockAgendaAsync(supplierOrgId, cancellationToken);

        var now = Now();
        var settings = await EnsureSettingsAsync(supplierOrgId, now, cancellationToken);
        settings.UrgentEnabled = content.Enabled;
        settings.UrgentFromMinute = content.FromMinute;
        settings.UrgentToMinute = content.ToMinute;
        settings.UrgentSurchargeCents = content.SurchargeCents;
        settings.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        logger.LogInformation("Supplier {OrgId}: urgent settings replaced", supplierOrgId);
        return ToUrgent(settings);
    }

    public async Task<SupplierCalendar> GetCalendarAsync(
        Guid supplierOrgId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default)
    {
        SupplierAgendaRange.Ensure(from, to, SupplierAgendaLimits.MaxCalendarDays);

        var startUtc = RomeCalendar.StartOfDayUtc(from);
        var endUtc = RomeCalendar.StartOfDayUtc(to.AddDays(1));

        var hours = await HoursOf(supplierOrgId).AsNoTracking().ToListAsync(cancellationToken);
        var closedDays = await ClosedDaysOfAsync(supplierOrgId, from, to, cancellationToken);
        var timeOff = await TimeOffOverlappingAsync(supplierOrgId, from, to, cancellationToken);
        var windows = await WindowsOverlappingAsync(supplierOrgId, startUtc, endUtc, cancellationToken);

        var agendaRequests = await requests.ListForCalendarAsync(supplierOrgId, from, to, cancellationToken);

        var guestOrders = await db.GuestSupplierOrders.AsNoTracking()
            .Where(o => o.SupplierOrgId == supplierOrgId && (o.StripeSandbox || o.StripeLive) && o.StripePaymentIntentId != null &&
                o.RequestedFor >= startUtc && o.RequestedFor < endUtc &&
                (o.State == GuestSupplierOrderState.Accepted || o.State == GuestSupplierOrderState.Completed ||
                 o.State == GuestSupplierOrderState.Disputed || o.State == GuestSupplierOrderState.Resolved ||
                 o.State == GuestSupplierOrderState.Released))
            .OrderBy(o => o.RequestedFor).ThenBy(o => o.Id)
            .Select(o => new SupplierGuestOrderAppointment(o.Id, o.RequestedFor, o.ServiceName)).ToListAsync(cancellationToken);

        return new SupplierCalendar(
            from,
            to,
            ToBands(hours),
            closedDays.Select(day => new SupplierClosedDay(day.Date, day.Source)).ToList(),
            timeOff,
            windows,
            agendaRequests)
        { GuestOrders = guestOrders };
    }

    internal sealed record GuestAppointment(Guid Id, DateTime Start, DateTime End, bool Confirmed);

    internal static Task<List<GuestAppointment>> GuestAppointmentsAsync(
        AppDbContext db, Guid supplierOrgId, DateOnly from, DateOnly to, DateTime now, CancellationToken ct)
    {
        var startUtc = RomeCalendar.StartOfDayUtc(from);
        var endUtc = RomeCalendar.StartOfDayUtc(to.AddDays(1));
        var pendingSince = now.AddMinutes(-15);
        return db.GuestSupplierOrders.AsNoTracking()
            .Where(o => o.SupplierOrgId == supplierOrgId && (o.StripeSandbox || o.StripeLive)
                && o.RequestedFor >= startUtc && o.RequestedFor < endUtc &&
                (o.State == GuestSupplierOrderState.Authorized || o.State == GuestSupplierOrderState.CardSaved ||
                 o.State == GuestSupplierOrderState.Accepted || o.State == GuestSupplierOrderState.PaymentProcessing ||
                 o.State == GuestSupplierOrderState.PaymentActionRequired || o.State == GuestSupplierOrderState.PaymentFailed ||
                 (o.State == GuestSupplierOrderState.Quoted && o.CreatedAt > pendingSince)))
            .Select(o => new GuestAppointment(o.Id, o.RequestedFor, o.ScheduledEndUtc ?? o.RequestedFor.AddHours(1),
                o.State == GuestSupplierOrderState.Accepted))
            .ToListAsync(ct);
    }

    public Task<SupplierPlanningInput> BuildPlanningInputAsync(
        Guid supplierOrgId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default) =>
        BuildPlanningInputAsync(supplierOrgId, from, to, exceptRequestId: null, cancellationToken);

    public async Task<SupplierPlanningInput> BuildPlanningInputAsync(
        Guid supplierOrgId,
        DateOnly from,
        DateOnly to,
        Guid? exceptRequestId,
        CancellationToken cancellationToken = default)
    {
        SupplierAgendaRange.Ensure(from, to, SupplierSlotPlanner.MaxRangeDays);

        var settings = await SettingsOf(supplierOrgId).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var rules = settings is null ? SupplierPlanningRules.Default : ToRules(settings);
        var urgent = settings is null ? SupplierUrgentSettings.Default : ToUrgent(settings);
        var hours = await HoursOf(supplierOrgId).AsNoTracking().ToListAsync(cancellationToken);
        var closedDays = await ClosedDaysOfAsync(supplierOrgId, from, to, cancellationToken);
        var timeOff = await TimeOffOverlappingAsync(supplierOrgId, from, to, cancellationToken);

        var windows = await WindowsOverlappingAsync(
            supplierOrgId,
            RomeCalendar.StartOfDayUtc(from.AddDays(-1)),
            RomeCalendar.StartOfDayUtc(to.AddDays(2)),
            cancellationToken);

        var occupancies = new List<SupplierOccupancy>();
        var extraOpenings = new List<SupplierInterval>();
        foreach (var window in windows)
        {
            switch (window.Kind)
            {
                case SupplierBusyWindowKind.ExtraOpening:
                    extraOpenings.Add(new SupplierInterval(window.StartUtc, window.EndUtc));
                    break;
                case SupplierBusyWindowKind.External:
                    occupancies.Add(SupplierOccupancy.External(window.StartUtc, window.EndUtc, window.Id));
                    break;
                default:
                    occupancies.Add(SupplierOccupancy.Block(window.StartUtc, window.EndUtc, window.Id));
                    break;
            }
        }

        // The requests of the supplier (SP-04): one with hours is a TimedRequest, which no slot may overlap (buffer included);
        // one that only has a day (the check-out day of its stay, the time still to agree) counts for the day's maximum and
        // takes no hour. A day more on each side, as for the windows. The request being moved is left out: it must not be in
        // its own way. Only a request that still is, or will be, a job of the supplier takes its time.
        var agendaRequests = await requests.ListForAgendaAsync(supplierOrgId, from.AddDays(-1), to.AddDays(1), cancellationToken);
        occupancies.AddRange(agendaRequests
            .Where(request => request.Id != exceptRequestId && ServiceRequestStateMachine.IsOpenJob(request.Status))
            .Select(request => request is { StartUtc: { } start, EndUtc: { } end }
                ? SupplierOccupancy.TimedRequest(start, end, request.Id, ServiceRequestStateMachine.IsTakenJob(request.Status))
                : SupplierOccupancy.DatedRequest(request.Date, request.Id, ServiceRequestStateMachine.IsTakenJob(request.Status))));

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var guests = await GuestAppointmentsAsync(db, supplierOrgId, from.AddDays(-1), to.AddDays(1), nowUtc, cancellationToken);
        occupancies.AddRange(guests.Where(g => g.Id != exceptRequestId)
            .Select(g => SupplierOccupancy.TimedRequest(g.Start, g.End, g.Id, g.Confirmed)));
        var liveHolds = await holds.ListLiveAsync(
            supplierOrgId,
            RomeCalendar.StartOfDayUtc(from.AddDays(-1)),
            RomeCalendar.StartOfDayUtc(to.AddDays(2)),
            nowUtc,
            cancellationToken);
        occupancies.AddRange(liveHolds.Select(hold => SupplierOccupancy.Hold(hold.StartUtc, hold.EndUtc, hold.ExpiresAtUtc)));

        return new SupplierPlanningInput(
            nowUtc,
            rules,
            ToBands(hours),
            timeOff.Select(entry => new SupplierDateRange(entry.FromDate, entry.ToDate)).ToList(),
            closedDays.Select(day => day.Date).ToHashSet(),
            extraOpenings,
            occupancies,
            closedDays.Where(day => day.Source == SupplierAvailabilitySource.ICalFeed).Select(day => day.Date).ToHashSet(),
            urgent);
    }

    public Task<IReadOnlyList<SupplierDayPlan>> PlanAsync(
        Guid supplierOrgId,
        DateOnly from,
        DateOnly to,
        SupplierSlotQuery query,
        CancellationToken cancellationToken = default) =>
        PlanAsync(supplierOrgId, from, to, query, exceptRequestId: null, cancellationToken);

    public async Task<IReadOnlyList<SupplierDayPlan>> PlanAsync(
        Guid supplierOrgId,
        DateOnly from,
        DateOnly to,
        SupplierSlotQuery query,
        Guid? exceptRequestId,
        CancellationToken cancellationToken = default)
    {
        var input = await BuildPlanningInputAsync(supplierOrgId, from, to, exceptRequestId, cancellationToken);
        return SupplierSlotPlanner.PlanRange(from, to, input, query);
    }

    private IQueryable<SupplierWorkingHours> HoursOf(Guid orgId) => HoursOf(db, orgId);

    private IQueryable<SupplierTimeOff> TimeOffOf(Guid orgId) => TimeOffOf(db, orgId);

    private IQueryable<SupplierBusyWindow> WindowsOf(Guid orgId) => WindowsOf(db, orgId);

    private IQueryable<SupplierBusyWindow> ManualWindowsOf(Guid orgId) => ManualWindowsOf(db, orgId);

    private IQueryable<SupplierSettings> SettingsOf(Guid orgId) => SettingsOf(db, orgId);

    // The static forms are internal so that a test can read the SQL they become on the PostgreSQL provider, without a server.
    // The tables are not tenant-filtered: the supplier org is always an explicit predicate.

    internal static IQueryable<SupplierWorkingHours> HoursOf(AppDbContext db, Guid orgId) =>
        db.SupplierWorkingHours.Where(h => h.OrgId == orgId);

    internal static IQueryable<SupplierTimeOff> TimeOffOf(AppDbContext db, Guid orgId) =>
        db.SupplierTimeOff.Where(t => t.OrgId == orgId);

    internal static IQueryable<SupplierBusyWindow> WindowsOf(AppDbContext db, Guid orgId) =>
        db.SupplierBusyWindows.Where(w => w.OrgId == orgId);

    internal static IQueryable<SupplierBusyWindow> ManualWindowsOf(AppDbContext db, Guid orgId) =>
        WindowsOf(db, orgId).Where(w => w.Source == SupplierBusyWindowSource.Manual && w.Kind != SupplierBusyWindowKind.External);

    internal static IQueryable<SupplierSettings> SettingsOf(AppDbContext db, Guid orgId) =>
        db.SupplierSettings.Where(s => s.OrgId == orgId);

    private async Task<List<SupplierAvailability>> ClosedDaysOfAsync(
        Guid orgId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken) =>
        await db.SupplierAvailability
            .AsNoTracking()
            .Where(a => a.OrgId == orgId && !a.Available && a.Date >= from && a.Date <= to)
            .OrderBy(a => a.Date)
            .ToListAsync(cancellationToken);

    private async Task<List<SupplierTimeOff>> TimeOffOverlappingAsync(
        Guid orgId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken) =>
        await TimeOffOf(orgId)
            .AsNoTracking()
            .Where(t => t.FromDate <= to && t.ToDate >= from)
            .OrderBy(t => t.FromDate)
            .ThenBy(t => t.ToDate)
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken);

    private async Task<List<SupplierBusyWindow>> WindowsOverlappingAsync(
        Guid orgId,
        DateTime startUtc,
        DateTime endUtc,
        CancellationToken cancellationToken) =>
        await WindowsOf(orgId)
            .AsNoTracking()
            .Where(w => w.StartUtc < endUtc && w.EndUtc > startUtc)
            .OrderBy(w => w.StartUtc)
            .ThenBy(w => w.EndUtc)
            .ThenBy(w => w.Id)
            .ToListAsync(cancellationToken);

    private async Task<SupplierSettings> EnsureSettingsAsync(Guid orgId, DateTime now, CancellationToken cancellationToken)
    {
        var settings = await SettingsOf(orgId).FirstOrDefaultAsync(cancellationToken);
        if (settings is not null)
            return settings;

        settings = new SupplierSettings { OrgId = orgId, CreatedAt = now, UpdatedAt = now };
        db.SupplierSettings.Add(settings);
        return settings;
    }

    private Task<IDbContextTransaction?> LockAgendaAsync(Guid orgId, CancellationToken cancellationToken) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken, CalendarSyncService.AvailabilityLock(orgId));

    private static async Task CommitAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
    {
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    private DateOnly Today() => _clock.TodayInRomeAsDateOnly();

    private static List<SupplierWeeklyBand> ToBands(IEnumerable<SupplierWorkingHours> rows) =>
        rows
            .OrderBy(row => SupplierAgendaRules.MondayFirst(row.Weekday))
            .ThenBy(row => row.StartMinute)
            .Select(row => new SupplierWeeklyBand(row.Weekday, row.StartMinute, row.EndMinute, row.Capacity))
            .ToList();

    private static SupplierSettingsView ToView(SupplierSettings settings) =>
        new(
            settings.OnlineBookingEnabled,
            settings.AutoAcceptRegulars,
            settings.NotifyNewRequests,
            settings.NotifyDayBeforeReminder,
            settings.NotifyPaymentMarked,
            settings.RespondWithinMinutes);

    private static SupplierUrgentSettings ToUrgent(SupplierSettings settings) =>
        new(settings.UrgentEnabled, settings.UrgentFromMinute, settings.UrgentToMinute, settings.UrgentSurchargeCents);

    private static SupplierPlanningRules ToRules(SupplierSettings settings) =>
        new(
            settings.BufferMinutes,
            settings.MaxJobsPerDay,
            settings.MinNoticeHours,
            settings.HorizonDays,
            settings.SlotStepMinutes,
            settings.ParallelJobs);
}
