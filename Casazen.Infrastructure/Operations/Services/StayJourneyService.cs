using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Entities;
using Casazen.Core.Operations.Services;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Cleaning.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Infrastructure.Users.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Operations.Services;

public sealed class StayJourneyService(
    AppDbContext db,
    TimeProvider clock,
    IConfiguration configuration,
    IOptions<GuestCheckInOptions> checkInOptions,
    IFeatureFlags? featureFlags = null,
    IConditionEvaluator? conditions = null,
    IBookingFlowSettingsService? flowSettings = null,
    UsualCleaningPlanner? usualCleaning = null) : IStayJourneyService
{
    public const int ClosedLookbackDays = 30;

    private static readonly PaymentStatus[] Collected = [PaymentStatus.Completed, PaymentStatus.PartiallyRefunded];

    private static readonly ServiceRequestStatus[] CleaningDone = [ServiceRequestStatus.Completato, ServiceRequestStatus.Pagato];

    private static readonly ServiceRequestStatus[] CleaningTaken = [ServiceRequestStatus.PresoInCarico, ServiceRequestStatus.InCorso];

    private static readonly ServiceRequestStatus[] CleaningVoid = [ServiceRequestStatus.Rifiutato, ServiceRequestStatus.Annullato];

    private sealed record Row(
        Guid Id, string BookingCode, BookingStatus Status, DateTime? NoShowAt, DateTime CheckIn, DateTime CheckOut, DateTime? ArrivedAt, int Guests,
        decimal Total, bool? ChannelCollects, string? ExpectedArrivalTime, DateTime? ManualReminderAt, DateTime? FirstReminderAt, DateTime? CancelledAt,
        string GuestFirstName, string GuestLastName, Guid PropertyId, string PropertyName, string? ShortCode, string Timezone, TimeOnly? CheckInFrom,
        TimeOnly? CheckOutBy, string? Country, string Currency, decimal Paid, int Registered, BookingSource Source, DateTime BookedAt);

    public async Task<StayJourneyEntry?> GetAsync(Guid orgId, Guid bookingId, CancellationToken ct = default)
    {
        var rows = await RowsAsync(db.Bookings.Where(b => b.OrgId == orgId && b.Id == bookingId), ct);
        return (await EntriesAsync(orgId, rows, ct)).SingleOrDefault();
    }

    public async Task<IReadOnlyList<StayJourneyEntry>> ListAsync(
        Guid orgId, HostScope scope, DateOnly from, DateOnly to, Guid? propertyId, bool includeClosed, CancellationToken ct = default)
    {
        var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var cancelledSince = clock.GetUtcNow().UtcDateTime.AddDays(-ClosedLookbackDays);
        var query = db.Bookings.InScope(scope)
            .Where(b => b.OrgId == orgId && b.CheckInDate >= start && b.CheckInDate < end && (propertyId == null || b.PropertyId == propertyId))
            .Where(b => (AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
                || (includeClosed && b.Status == BookingStatus.Cancelled && b.CancelledAt >= cancelledSince));
        return await EntriesAsync(orgId, await RowsAsync(query, ct), ct);
    }

    public async Task<IReadOnlyList<StayJourneyEntry>> InHouseAsync(Guid orgId, HostScope scope, DateOnly day, Guid? propertyId, CancellationToken ct = default)
    {
        var start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var today = clock.TodayInRome();
        var query = db.Bookings.InScope(scope)
            .Where(b => b.OrgId == orgId && b.CheckInDate < start && b.CheckOutDate >= start && b.CheckOutDate >= today && (propertyId == null || b.PropertyId == propertyId))
            .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.Status != BookingStatus.CheckedOut && b.NoShowAt == null);
        return await EntriesAsync(orgId, await RowsAsync(query, ct), ct);
    }

    public async Task<IReadOnlyDictionary<Guid, StayJourney>> ForBookingsAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct = default)
    {
        if (bookingIds.Count == 0)
            return new Dictionary<Guid, StayJourney>();
        var ids = bookingIds.ToList();
        var rows = await RowsAsync(db.Bookings.Where(b => b.OrgId == orgId && ids.Contains(b.Id)
            && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null), ct);
        return (await EntriesAsync(orgId, rows, ct)).ToDictionary(e => e.Booking.BookingId, e => e.Journey);
    }

    public async Task<StayJourneySettingsView> GetSettingsAsync(Guid orgId, CancellationToken ct = default)
    {
        var settings = await db.Set<StayJourneySettings>().AsNoTracking().SingleOrDefaultAsync(s => s.OrgId == orgId, ct);
        return await ViewAsync(orgId, settings, ct);
    }

    public async Task<StayJourneySettingsView> SaveSettingsAsync(Guid orgId, StayJourneySettingsCommand command, string userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!StayJourneyPolicy.AllowedThresholds.Contains(command.BlockedThresholdHours))
            throw new DomainRuleException(StayJourneyErrors.ThresholdInvalid, StayJourneyErrors.ThresholdInvalidMessageKey, string.Join(", ", StayJourneyPolicy.AllowedThresholds));
        var disabled = (command.DisabledSteps ?? []).Select(s => s?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        if (disabled.FirstOrDefault(s => !StayStepKeys.Ordered.Contains(s, StringComparer.Ordinal)) is { } unknown)
            throw new DomainRuleException(StayJourneyErrors.StepUnknown, StayJourneyErrors.StepUnknownMessageKey, unknown);
        if (disabled.FirstOrDefault(StayStepKeys.Required.Contains) is { } required)
            throw new DomainRuleException(StayJourneyErrors.StepRequired, StayJourneyErrors.StepRequiredMessageKey, required);

        var settings = await db.Set<StayJourneySettings>().SingleOrDefaultAsync(s => s.OrgId == orgId, ct);
        if (settings is null)
        {
            settings = new StayJourneySettings { OrgId = orgId };
            db.Add(settings);
        }

        var reminders = command.GuestReminders ?? new StayJourneyGuestReminders(true, true, true);
        settings.BlockedThresholdHours = command.BlockedThresholdHours;
        settings.DisabledSteps = string.Join(',', StayStepKeys.Ordered.Where(disabled.Contains));
        settings.RemindSevenDaysBefore = reminders.SevenDaysBefore;
        settings.RemindTwoDaysBefore = reminders.TwoDaysBefore;
        settings.RemindArrivalDayAt10 = reminders.ArrivalDayAt10;
        settings.UpdatedByUserId = userId;
        settings.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return await ViewAsync(orgId, settings, ct);
    }

    public async Task RecordReminderAsync(Guid orgId, Guid bookingId, DateTime sentAt, CancellationToken ct = default) =>
        await db.Bookings.Where(b => b.OrgId == orgId && b.Id == bookingId)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.CheckInManualReminderAt, sentAt), ct);

    private async Task<StayJourneySettingsView> ViewAsync(Guid orgId, StayJourneySettings? settings, CancellationToken ct)
    {
        var modules = (await CommercialModuleAccess.ResolveAsync(db, orgId, configuration, ct)).Modules;
        var disabled = DisabledOf(settings);
        var steps = StayStepKeys.Ordered
            .Select(key => new StayJourneyStepSetting(
                key, !disabled.Contains(key), !StayStepKeys.Required.Contains(key), StayStepKeys.ModuleOf(key),
                StayStepKeys.ModuleOf(key) is not { } module || modules.Contains(module, StringComparer.Ordinal)))
            .ToList();
        return new StayJourneySettingsView(
            settings?.BlockedThresholdHours ?? StayJourneyPolicy.DefaultThresholdHours,
            StayJourneyPolicy.AllowedThresholds,
            steps,
            new StayJourneyGuestReminders(settings?.RemindSevenDaysBefore ?? true, settings?.RemindTwoDaysBefore ?? true, settings?.RemindArrivalDayAt10 ?? true),
            settings?.UpdatedAt,
            await UserShortNames.ReferenceOfAsync(db, settings?.UpdatedByUserId, ct));
    }

    private static HashSet<string> DisabledOf(StayJourneySettings? settings) =>
        settings is null || string.IsNullOrWhiteSpace(settings.DisabledSteps)
            ? new HashSet<string>(StringComparer.Ordinal)
            : settings.DisabledSteps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);

    private static Task<List<Row>> RowsAsync(IQueryable<Booking> bookings, CancellationToken ct) =>
        bookings.AsNoTracking()
            .Select(b => new Row(
                b.Id, b.BookingCode, b.Status, b.NoShowAt, b.CheckInDate, b.CheckOutDate, b.ArrivedAt, b.NumberOfGuests, b.TotalPrice, b.OtaCompanyCollect,
                b.ExpectedArrivalTime, b.CheckInManualReminderAt, b.FirstCheckInReminderSentAt, b.CancelledAt, b.Guest.FirstName, b.Guest.LastName,
                b.PropertyId, b.Property.Name, b.Property.ShortCode, b.Property.Timezone, b.Property.CheckInFrom, b.Property.CheckOutBy, b.Property.Country,
                b.Property.Currency, b.Payments.Where(p => Collected.Contains(p.Status)).Sum(p => p.Amount - p.RefundedAmount), b.StayGuests.Count(), b.Source,
                b.CreatedAt))
            .ToListAsync(ct);

    private async Task<IReadOnlyList<StayJourneyEntry>> EntriesAsync(Guid orgId, IReadOnlyList<Row> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
            return [];
        var now = clock.GetUtcNow().UtcDateTime;
        var ids = rows.Select(r => r.Id).ToList();
        var propertyIds = rows.Select(r => r.PropertyId).Distinct().ToList();

        var settings = await db.Set<StayJourneySettings>().AsNoTracking().SingleOrDefaultAsync(s => s.OrgId == orgId, ct);
        var policy = new StayJourneyPolicy(settings?.BlockedThresholdHours ?? StayJourneyPolicy.DefaultThresholdHours, DisabledOf(settings));
        var modules = (await CommercialModuleAccess.ResolveAsync(db, orgId, configuration, ct)).Modules;
        var identification = modules.Contains("identification", StringComparer.Ordinal);
        var operations = modules.Contains("operations", StringComparer.Ordinal);

        var sessions = (await db.GuestCheckInSessions.AsNoTracking()
                .Where(s => s.OrgId == orgId && ids.Contains(s.BookingId))
                .Select(s => new { s.BookingId, s.Status, s.ExpiresAt, s.CreatedAt, s.ReminderSentAt })
                .ToListAsync(ct))
            .GroupBy(s => s.BookingId)
            .ToList();
        var latestSessions = sessions.ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CreatedAt).First());
        // A link issued after a completed check-in asks only for the identity again (IdentityRedoSessions): the identity step tracks it, the check-in stays done.
        var completedCheckIns = sessions
            .Where(g => g.Any(s => s.Status is GuestCheckInSessionStatus.Completo or GuestCheckInSessionStatus.AlloggiatiInviato))
            .Select(g => g.Key)
            .ToHashSet();

        var biometricOn = identification && await db.BiometricSettings.AsNoTracking().AnyAsync(s => s.OrgId == orgId && s.Enabled, ct);
        var logs = (await db.BiometricVerificationLogs.AsNoTracking()
                .Where(l => l.OrgId == orgId && ids.Contains(l.BookingId))
                .Select(l => new { l.BookingId, l.Outcome, l.Method, l.CreatedAt })
                .ToListAsync(ct))
            .GroupBy(l => l.BookingId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.CreatedAt).First());
        var awaitingOperator = (await db.GuestCheckInSessions.Where(s => s.OrgId == orgId && ids.Contains(s.BookingId)).Unanswered(db)
            .Select(s => s.BookingId).ToListAsync(ct)).ToHashSet();
        var awaitingPhoto = (await VerificationHandOff.AwaitingReplacementPhoto(db, orgId).Where(id => ids.Contains(id)).ToListAsync(ct)).ToHashSet();

        var reports = (await db.AlloggiatiWebReports.AsNoTracking()
                .Where(r => r.OrgId == orgId && ids.Contains(r.BookingId))
                .Select(r => new { r.BookingId, r.Status })
                .ToListAsync(ct))
            .ToLookup(r => r.BookingId, r => r.Status);
        var swissDays = (await db.SwissNotificationDeclarations.AsNoTracking()
                .Where(d => d.OrgId == orgId && propertyIds.Contains(d.PropertyId))
                .Select(d => new { d.PropertyId, d.ArrivalDay })
                .ToListAsync(ct))
            .Select(d => (d.PropertyId, d.ArrivalDay)).ToHashSet();

        var codes = (await db.PropertyAccessCodes.AsNoTracking().Where(c => propertyIds.Contains(c.PropertyId)).Select(c => c.PropertyId).Distinct().ToListAsync(ct))
            .ToHashSet();
        var released = (await db.AccessCodeReleaseLogs.AsNoTracking().Where(l => l.OrgId == orgId && ids.Contains(l.BookingId)).Select(l => l.BookingId)
            .Distinct().ToListAsync(ct)).ToHashSet();

        var cleanings = (await db.ServiceRequests.AsNoTracking()
                .Where(r => r.OrgId == orgId && r.BookingId != null && ids.Contains(r.BookingId.Value) && r.Category == ServiceCategories.Cleaning
                    && !CleaningVoid.Contains(r.Status))
                .Select(r => new { BookingId = r.BookingId!.Value, r.Status })
                .ToListAsync(ct))
            .ToLookup(r => r.BookingId, r => r.Status);
        var staffCleanings = (await db.InternalActivities.AsNoTracking()
                .Where(a => a.OrgId == orgId && a.BookingId != null && ids.Contains(a.BookingId.Value) && a.ActivityType == InternalActivity.CleaningActivityType
                    && a.Status != InternalActivity.StatusCancelled)
                .Select(a => new { BookingId = a.BookingId!.Value, a.Status, a.StaffUserId })
                .ToListAsync(ct))
            .ToLookup(a => a.BookingId, a => a.Status == InternalActivity.StatusCompleted ? StayCleaningFact.Done
                : a.StaffUserId != null ? StayCleaningFact.Assigned : StayCleaningFact.Unassigned);
        var cleaningFacts = rows.ToDictionary(r => r.Id, r => CleaningOf(cleanings[r.Id], staffCleanings[r.Id]));
        var byRoutine = await CleaningByRoutineAsync(orgId, rows, cleaningFacts, operations, now, ct);
        var linkScheduledUntil = await CheckInLinkScheduledUntilAsync(orgId, identification, ct);

        var reminderDays = Math.Max(0, checkInOptions.Value.ReminderDaysBefore);
        return rows.Select(row =>
        {
            var arrival = DateOnly.FromDateTime(row.CheckIn);
            var departure = DateOnly.FromDateTime(row.CheckOut);
            var timezone = string.IsNullOrWhiteSpace(row.Timezone) ? "Europe/Rome" : row.Timezone;
            var arrivalAt = TimezoneHelper.ConvertLocalToUtc(arrival.ToDateTime(row.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime), timezone);
            var departureAt = TimezoneHelper.ConvertLocalToUtc(departure.ToDateTime(row.CheckOutBy ?? BookingFlowRules.FallbackCheckOutTime), timezone);
            var today = DateOnly.FromDateTime(TimezoneHelper.ConvertUtcToLocal(now, timezone));
            var session = latestSessions.GetValueOrDefault(row.Id);
            var checkIn = session is null ? StayCheckInFact.NotSent
                : completedCheckIns.Contains(row.Id) ? StayCheckInFact.Completed
                : session.Status == GuestCheckInSessionStatus.Scaduto || session.ExpiresAt < now ? StayCheckInFact.Expired
                : session.Status == GuestCheckInSessionStatus.InCompilazione ? StayCheckInFact.InProgress
                : StayCheckInFact.Sent;
            var log = logs.GetValueOrDefault(row.Id);
            var identity = log is { Outcome: BiometricOutcome.Accept } ? StayIdentityFact.Approved
                : awaitingOperator.Contains(row.Id) ? StayIdentityFact.AwaitingOperator
                : awaitingPhoto.Contains(row.Id) ? StayIdentityFact.AwaitingPhoto
                : log is { Outcome: BiometricOutcome.Reject, Method: VerificationMethod.Operator } ? StayIdentityFact.Rejected
                : StayIdentityFact.NotStarted;
            var swiss = string.Equals(row.Country?.Trim(), "CH", StringComparison.OrdinalIgnoreCase);
            var italian = string.IsNullOrWhiteSpace(row.Country) || string.Equals(row.Country.Trim(), "IT", StringComparison.OrdinalIgnoreCase);
            var cancelled = row.Status == BookingStatus.Cancelled;
            var arrived = row.Status == BookingStatus.CheckedIn || row.ArrivedAt is not null || row.Status == BookingStatus.CheckedOut;
            var registered = row.Guests > 0 ? Math.Min(row.Registered, row.Guests) : row.Registered;

            var facts = new StayJourneyFacts(
                row.Id, arrivalAt, departureAt, swiss, row.Total, row.Paid, row.ChannelCollects == true, row.Currency,
                checkIn, row.Guests, checkIn == StayCheckInFact.Completed ? Math.Max(registered, row.Guests) : registered,
                biometricOn || (identification && log is not null), identity,
                cancelled ? StayAlloggiatiFact.NotDue
                    : italian ? AlloggiatiOf(reports[row.Id].ToList(), arrival, today)
                    : swiss ? (swissDays.Contains((row.PropertyId, arrival)) ? StayAlloggiatiFact.Sent : today >= arrival ? StayAlloggiatiFact.ToSend : StayAlloggiatiFact.Scheduled)
                    : StayAlloggiatiFact.NotDue,
                codes.Contains(row.PropertyId), released.Contains(row.Id), arrived, row.Status == BookingStatus.CheckedOut, operations,
                cleaningFacts[row.Id],
                row.ExpectedArrivalTime,
                byRoutine.Contains(row.Id),
                row.Status == BookingStatus.Confirmed && linkScheduledUntil is { } until && arrival > until,
                IdentityAvailable: identification);
            var journey = StayJourneyRules.Compute(facts, policy, now);
            if (cancelled)
                journey = journey with { ArrivalBlocked = false, BlockedReason = null, NextAction = null, PendingDecisions = 0 };

            DateTime? automatic = null;
            if (checkIn != StayCheckInFact.Completed && session?.ReminderSentAt is null && !cancelled)
            {
                var at = arrival.AddDays(-reminderDays).ToDateTime(new TimeOnly(8, 0), DateTimeKind.Utc);
                automatic = at > now ? at : null;
            }

            var last = new[] { row.ManualReminderAt, session?.ReminderSentAt, row.FirstReminderAt }.Max();
            return new StayJourneyEntry(
                new StayBookingHeader(
                    row.Id, BookingCodes.Format(row.BookingCode), $"{row.GuestFirstName} {row.GuestLastName}".Trim(), row.PropertyId, row.PropertyName,
                    row.ShortCode, timezone, arrival, departure, arrivalAt, row.Guests, facts.GuestsCompleted, cancelled, last, automatic,
                    row.ExpectedArrivalTime),
                journey);
        }).ToList();
    }

    private static StayCleaningFact CleaningOf(IEnumerable<ServiceRequestStatus> requests, IEnumerable<StayCleaningFact> staff)
    {
        // Every request names its supplier: until it is taken it waits for the supplier's answer, not for the host.
        var facts = requests.Select(status => CleaningDone.Contains(status) ? StayCleaningFact.Done
            : CleaningTaken.Contains(status) ? StayCleaningFact.Assigned
            : StayCleaningFact.Requested).Concat(staff).ToList();
        return facts.Count == 0 ? StayCleaningFact.None
            : facts.Contains(StayCleaningFact.Done) ? StayCleaningFact.Done
            : facts.Contains(StayCleaningFact.Assigned) ? StayCleaningFact.Assigned
            : facts.Contains(StayCleaningFact.Requested) ? StayCleaningFact.Requested
            : StayCleaningFact.Unassigned;
    }

    // A routine creates the cleaning only with the routines on and the AI module, which every run of a routine needs.
    private async Task<IReadOnlySet<Guid>> CleaningByRoutineAsync(
        Guid orgId, IReadOnlyList<Row> rows, IReadOnlyDictionary<Guid, StayCleaningFact> cleaningFacts, bool operations, DateTime now, CancellationToken ct)
    {
        // An unassigned entry of the calendar is only a placeholder: the automation takes its place.
        var open = rows.Where(r => (cleaningFacts[r.Id] is StayCleaningFact.None or StayCleaningFact.Unassigned) && r.Status != BookingStatus.Cancelled).ToList();
        if (open.Count == 0 || !operations)
            return new HashSet<Guid>();

        IReadOnlySet<Guid> usual = usualCleaning is null ? new HashSet<Guid>() : await usualCleaning.CoveredAsync(orgId, open.Select(r => r.Id).ToList(), ct);

        if (conditions is null || featureFlags?.IsEnabled(FeatureFlags.Routines) != true
            || !await CommercialModuleAccess.HasAsync(db, orgId, CommercialAddon.Ai, configuration, ct))
            return usual;

        var stays = open.Select(r => new RoutineCleaningStay(
            r.Id, r.PropertyId, r.Source, r.CheckIn, r.CheckOut, r.Guests, r.BookedAt,
            new StayTriggerClock(DateOnly.FromDateTime(r.CheckIn), DateOnly.FromDateTime(r.CheckOut), r.CheckInFrom, r.CheckOutBy, RomeCalendar.ZoneOf(r.Timezone),
                r.Status == BookingStatus.CheckedIn || r.ArrivedAt is not null || r.Status == BookingStatus.CheckedOut, r.Status == BookingStatus.CheckedOut, r.ArrivedAt, r.BookedAt))).ToList();
        return usual.Union(await RoutineCleaningCoverage.CoveredAsync(db, conditions, orgId, stays, now, ct)).ToHashSet();
    }

    // GuestCheckInSendJob sends the link of a confirmed stay on its own from this many days before the arrival: until then nothing is missing.
    private async Task<DateOnly?> CheckInLinkScheduledUntilAsync(Guid orgId, bool identification, CancellationToken ct)
    {
        if (!identification)
            return null;
        var flow = flowSettings is null ? null : await flowSettings.GetAsync(orgId, ct);
        if (flow is { SendsCheckInLink: false })
            return null;
        return clock.TodayInRomeAsDateOnly().AddDays(flow?.CheckInLinkDaysBefore ?? checkInOptions.Value.SendWindowDays);
    }

    private static StayAlloggiatiFact AlloggiatiOf(IReadOnlyList<AlloggiatiWebStatus> statuses, DateOnly arrival, DateOnly today)
    {
        if (statuses.Count > 0 && statuses.All(AlloggiatiStatusRules.IsNotDue))
            return StayAlloggiatiFact.NotDue;
        if (statuses.Count > 0 && statuses.All(s => AlloggiatiStatusRules.IsSent(s) || AlloggiatiStatusRules.IsEntrusted(s) || AlloggiatiStatusRules.IsNotDue(s)))
            return StayAlloggiatiFact.Sent;
        if (statuses.Any(AlloggiatiStatusRules.IsFailure))
            return StayAlloggiatiFact.Failed;
        return today >= arrival ? StayAlloggiatiFact.ToSend : StayAlloggiatiFact.Scheduled;
    }
}
