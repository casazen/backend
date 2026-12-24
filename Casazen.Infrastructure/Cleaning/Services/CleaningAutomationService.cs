using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="ICleaningAutomationService" />
/// <remarks>
/// <list type="bullet">
/// <item><b>Which stays.</b> The ones that happen: the statuses and the no-show mark of <see cref="AlloggiatiStatusRules"/> (the one definition of a stay that is due), so a
/// request, a hold, a cancelled stay and a no-show get no cleaning. A property with no setup, or with an inactive one, is not automated.</item>
/// <item><b>Once for each stay.</b> The check, the request or the activity and the <see cref="StayCleaning"/> row that keys them are done under the advisory lock of the stay
/// and in one transaction (<see cref="PostgresAdvisoryLocks.Scope.CleaningAutomation"/>): a second call finds the row and creates nothing. The stay, the setup and the key are read
/// after the lock, and the two follow-ups of the changes of the stay take the same lock first: a change that comes while the cleaning is being made waits for it and finds its key. A cleaning someone else asked for
/// (a request or an activity of the stay that is not cancelled) counts as the cleaning of the stay: the automation never adds a second one.</item>
/// <item><b>The supplier path</b> is the request of the host, with every check it has (the supplier active and covering the comune, the supplier's calendar, the backups and the
/// timeouts under their flags): the time is the check-out day at the time of the setup on the clock of the property, the length the one of the setup, the price the agreed one
/// (its estimated amount) with the note «prezzo concordato». <b>The staff path</b> is a staff activity of type Cleaning assigned to the member, at the same time, with its cost
/// as the internal rate (none when the setup has no price) and the recharge to the owner, always: a cost entered later is recharged too. The member is checked again: one deactivated, or who lost the property, gets nothing.</item>
/// <item><b>When it cannot be created</b> (a supplier suspended or busy, a member who left) nothing is saved and the outcome is <see cref="CleaningAutomationOutcome.Failed"/> with
/// the code of the rule that stopped it; the host is told at once: the "To do" of a stay that ended without a cleaning (<see cref="ActivityType.CleaningDue"/>, the item the host
/// already knows) and a popup alert to the people of the property. An unexpected error (a database error, a timeout) is a failure too, with the code
/// <see cref="CleaningAutomationCodes.CreationFailed"/>, and the host is told the same way: the routine engine runs a routine once for each event, so a delivery of the event
/// again would run nothing. Only a cancelled call is not a failure of the cleaning: it goes on as the cancellation it is.</item>
/// <item><b>Changes of the stay</b> move the cleaning (a staff activity not started; a request nobody answered, with no backup, no proposal and no quote), or leave it to the
/// host (a "To do" <see cref="ActivityType.CleaningDateChanged"/> and an alert) when the supplier took it or has an offer waiting; a cancelled stay cancels it unless the work
/// started, and the supplier is told by the notice of a cancellation. A cleaning started, done or cancelled is left alone. The request they act on is the one the host follows:
/// when a backup supplier took the job in place of the primary (SP-BKP) it is the backup, not the primary the key points at.</item>
/// <item>Behind <c>Features:Routines</c>; the org is the caller's in every query; no personal data in the logs, the notes or the alerts.</item>
/// </list>
/// </remarks>
public sealed class CleaningAutomationService(
    AppDbContext db,
    IServiceRequestService serviceRequests,
    IInternalActivityService activities,
    IAlertRouter alertRouter,
    IFeatureFlags featureFlags,
    TimeProvider timeProvider,
    ILogger<CleaningAutomationService> logger,
    ISupplierComuneMatcher? comuneMatcher = null,
    IConfiguration? configuration = null,
    ServiceRequestNotifier? notifier = null) : ICleaningAutomationService
{
    internal const string RequestNoteKey = "CleaningAutomation_RequestNote";


    internal const string CancelReasonKey = "CleaningAutomation_CancelReason";

    internal const string DateChangedReasonKey = "TodoReason_CleaningDateChanged";

    internal const string SystemUserId = "system:cleaning-automation";

    internal sealed record StayFacts(
        Guid BookingId,
        Guid PropertyId,
        BookingStatus Status,
        DateTime? NoShowAt,
        DateTime CheckOutDate,
        string? Timezone,
        TimeOnly? CheckOutBy,
        RentalMode RentalMode,
        string OwnerId,
        string? ResponsibleUserId,
        string? Currency);

    internal static (PostgresAdvisoryLocks.Scope Scope, string Key) StayLock(Guid bookingId) =>
        (PostgresAdvisoryLocks.Scope.CleaningAutomation, bookingId.ToString("N"));

    public async Task<CleaningAutomationResult> CreateForStayAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.Routines) || !await CommercialModuleAccess.HasAsync(db, orgId, "operations", configuration, cancellationToken))
            return new CleaningAutomationResult(CleaningAutomationOutcome.ModuleOff);

        StayFacts stay;
        PropertyCleaningSetup setup;
        CleaningAutomationResult? done = null;
        string? failureCode = null;

        await using (var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken, StayLock(bookingId)))
        {
            var plan = await ReadPlanAsync(orgId, bookingId, cancellationToken);
            if (plan.Settled is { } settled)
                return settled;

            stay = plan.Stay!;
            setup = plan.Setup!;

            try
            {
                if (await CleanerRefusalAsync(orgId, stay, setup, cancellationToken) is { } refusal)
                    throw refusal;

                done = await CreateRequestAsync(orgId, stay, setup, cancellationToken);
                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);
            }
            catch (DomainException ex)
            {
                failureCode = ex.Code;
            }
            catch (NotFoundException ex)
            {
                failureCode = ex.Code ?? "not_found";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not a rule: a database error, a timeout, a queue that refuses. It is a failure of the cleaning like any other, told to the host below, and it never waits for the bus to
                // deliver the event again: the routine engine runs a routine once for each event (its execution is kept even when it failed), so a second delivery would run nothing and
                // the stay would stay without a cleaning and without a word. Only the type of the error is logged (its message may carry data).
                logger.LogError(
                    "The automatic cleaning of stay {BookingId} of org {OrgId} failed on an unexpected error ({Error})",
                    bookingId, orgId, ex.GetType().Name);
                failureCode = CleaningAutomationCodes.CreationFailed;
            }
        }

        if (failureCode is not null)
        {
            // Nothing is left of the attempt (the transaction is gone, or the rule refused before any write): what it added to the unit of work is forgotten, so the save of the
            // "To do" below is not a second try of the creation. The host is told, and the event is consumed: a retry would be refused the same way.
            DiscardPendingChanges();
            logger.LogWarning(
                "No automatic cleaning for stay {BookingId} of org {OrgId}: {Code}",
                bookingId, orgId, failureCode);
            if (!await BookingTodoItems.WasRaisedAsync(db, orgId, ActivityType.CleaningDue, bookingId, cancellationToken))
            {
                await BookingCleaningActivityHandler.RaiseCleaningDueAsync(
                    db, activities, timeProvider, logger, orgId, bookingId, stay.PropertyId, stay.CheckOutDate, cancellationToken);
            }

            await AlertAsync(orgId, stay, deadline: null, cancellationToken);
            return new CleaningAutomationResult(CleaningAutomationOutcome.Failed, failureCode);
        }

        await CloseCleaningDueAsync(orgId, bookingId, cancellationToken);

        logger.LogInformation(
            "Automatic cleaning of stay {BookingId} of org {OrgId} created for the {Kind} of property {PropertyId}",
            bookingId, orgId, setup.CleanerKind, stay.PropertyId);
        return done!;
    }

    public async Task<CleaningAutomationPreview> PreviewForStayAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.Routines))
            return new CleaningAutomationPreview(CleaningAutomationOutcome.ModuleOff);

        var plan = await ReadPlanAsync(orgId, bookingId, cancellationToken);
        if (plan.Settled is { } settled)
            return new CleaningAutomationPreview(settled.Outcome, settled.Code);

        var stay = plan.Stay!;
        var setup = plan.Setup!;
        if (await CleanerRefusalAsync(orgId, stay, setup, cancellationToken) is { } refusal)
            return new CleaningAutomationPreview(CleaningAutomationOutcome.Failed, refusal.Code);

        if (setup.CleanerKind == PropertyCleanerKind.Supplier
            && await SupplierRefusalAsync(orgId, stay, setup.SupplierOrgId!.Value, cancellationToken) is { } supplierRefusal)
        {
            return new CleaningAutomationPreview(CleaningAutomationOutcome.Failed, supplierRefusal);
        }

        return await UsableStartAsync(orgId, stay, setup, cancellationToken) is { } start
            ? new CleaningAutomationPreview(CleaningAutomationOutcome.Created, null, await TargetAsync(orgId, stay, setup, start, cancellationToken))
            : new CleaningAutomationPreview(CleaningAutomationOutcome.Failed, CleaningAutomationCodes.NoTimeLeft);
    }

    private sealed record StayPlan(CleaningAutomationResult? Settled, StayFacts? Stay, PropertyCleaningSetup? Setup);

    private async Task<StayPlan> ReadPlanAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken)
    {
        var stay = await ReadStayAsync(orgId, bookingId, cancellationToken);
        if (stay is null)
            return new StayPlan(new CleaningAutomationResult(CleaningAutomationOutcome.Failed, CleaningAutomationCodes.StayNotFound), null, null);

        if (!IsDue(stay))
            return new StayPlan(new CleaningAutomationResult(CleaningAutomationOutcome.StayNotActive), stay, null);

        var setup = await db.PropertyCleaningSetups
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OrgId == orgId && s.PropertyId == stay.PropertyId && s.Active, cancellationToken);
        if (setup is null)
            return new StayPlan(new CleaningAutomationResult(CleaningAutomationOutcome.NotConfigured), stay, null);

        var existing = await db.StayCleanings
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.OrgId == orgId && c.BookingId == bookingId, cancellationToken);
        if (existing is not null)
        {
            return new StayPlan(
                new CleaningAutomationResult(CleaningAutomationOutcome.AlreadyCreated, null, existing.ServiceRequestId, existing.InternalActivityId), stay, setup);
        }

        if (await IsAlreadyPlannedAsync(orgId, bookingId, cancellationToken))
            return new StayPlan(new CleaningAutomationResult(CleaningAutomationOutcome.AlreadyPlanned), stay, setup);

        return new StayPlan(null, stay, setup);
    }

    private async Task<DomainRuleException?> CleanerRefusalAsync(Guid orgId, StayFacts stay, PropertyCleaningSetup setup, CancellationToken cancellationToken)
    {
        // The staff option is gone (a collaborator registers as a supplier): a setup saved before keeps stopping, with the host asked to choose a supplier.
        if (setup.CleanerKind != PropertyCleanerKind.Supplier)
            return new DomainRuleException(CleaningAutomationCodes.StaffNotSupported, "CleaningAutomationStaffNotSupported");

        if (setup is not { SupplierOrgId: not null, PriceCents: not null })
            return new DomainRuleException(CleaningAutomationCodes.SetupInvalid, "CleaningAutomationSetupInvalid");

        // Nothing is converted: the price of the setup is in the currency of the property. Unless the host may use suppliers of another currency, the supplier must work in
        // it, and a supplier that changed currency since the setup was saved, or a property that did, gets no request.
        var profile = await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => sp.OrgId == setup.SupplierOrgId)
            .FirstOrDefaultAsync(cancellationToken);
        var currency = StayCurrency.Normalize(stay.Currency);
        return profile is null || SupplierCurrency.ServesCleaning(profile, currency, featureFlags)
            ? null
            : new DomainRuleException(
                CleaningAutomationCodes.SupplierCurrencyMismatch, "CleaningAutomationSupplierCurrencyMismatch", SupplierCurrency.Of(profile), currency);
    }

    // The creation leaves these checks to the request itself (same codes); the preview runs them so that a test never promises a request the supplier rules would refuse.
    private async Task<string?> SupplierRefusalAsync(Guid orgId, StayFacts stay, Guid supplierOrgId, CancellationToken cancellationToken)
    {
        var supplier = await SupplierServiceCatalogService.SuppliersForProperty(db, orgId, stay.PropertyId)
            .AsNoTracking()
            .FirstOrDefaultAsync(sp => sp.OrgId == supplierOrgId, cancellationToken);
        if (supplier is null)
            return ServiceRequestErrorCodes.SupplierNotFound;

        if (supplier.Status != SupplierStatus.Active)
            return ServiceRequestErrorCodes.SupplierInactive;

        if (comuneMatcher is null)
            return null;

        var property = await db.Properties.AsNoTracking().FirstAsync(p => p.Id == stay.PropertyId && p.OrgId == orgId, cancellationToken);
        return await comuneMatcher.CoversAsync(supplier, ComuneTarget.ForProperty(property), cancellationToken)
            ? null
            : ServiceRequestErrorCodes.SupplierOutsideComune;
    }

    private async Task<CleaningAutomationTarget> TargetAsync(
        Guid orgId, StayFacts stay, PropertyCleaningSetup setup, DateTime start, CancellationToken cancellationToken)
    {
        var duration = CleaningSchedule.DurationOf(setup.DurationMinutes);
        var currency = StayCurrency.Normalize(stay.Currency);
        var timeZone = RomeCalendar.ZoneOf(stay.Timezone).Id;

        var supplierOrgId = setup.SupplierOrgId!.Value;
        var supplierName = await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => sp.OrgId == supplierOrgId)
            .Select(sp => sp.LegalName)
            .FirstOrDefaultAsync(cancellationToken);
        var links = await db.TrustedSuppliers
            .AsNoTracking()
            .Where(t => t.OrgId == orgId && t.SupplierOrgId == supplierOrgId)
            .Select(t => t.AssignedPropertyIds)
            .ToListAsync(cancellationToken);
        var trusted = links.Any(assigned => assigned.Count == 0 || assigned.Contains(stay.PropertyId));
        var mustAcceptCode = await serviceRequests.AgreedRequestAutoAcceptBlockerAsync(orgId, stay.PropertyId, supplierOrgId, start, duration, cancellationToken);
        var backups = mustAcceptCode is not null
                      && featureFlags.IsEnabled(FeatureFlags.SupplierRequestBackups)
                      && await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.SupplierBackupsEnabled).FirstOrDefaultAsync(cancellationToken);

        return new CleaningAutomationTarget(
            PropertyCleanerKind.Supplier,
            supplierName,
            trusted,
            start,
            timeZone,
            duration,
            setup.PriceCents,
            currency,
            SupplierMustAccept: mustAcceptCode is not null,
            backups,
            mustAcceptCode);
    }

    private async Task<DateTime?> UsableStartAsync(Guid orgId, StayFacts stay, PropertyCleaningSetup setup, CancellationToken ct)
    {
        var planned = await StartForAsync(orgId, stay, setup, ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (!CleaningSchedule.HasPassed(planned, now))
            return planned;

        var checkOutDay = stay.CheckOutDate.Date;
        var next = await db.Bookings
            .AsNoTracking()
            .Where(b => b.OrgId == orgId && b.PropertyId == stay.PropertyId && b.Id != stay.BookingId && b.NoShowAt == null
                && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.CheckInDate >= checkOutDay)
            .OrderBy(b => b.CheckInDate)
            .Select(b => new { b.CheckInDate, b.Property.CheckInFrom })
            .FirstOrDefaultAsync(ct);
        DateTime? nextArrival = next is null
            ? null
            : RomeCalendar.ToUtc(DateOnly.FromDateTime(next.CheckInDate), next.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime, RomeCalendar.ZoneOf(stay.Timezone));

        var duration = CleaningSchedule.DurationOf(setup.DurationMinutes);
        var left = CleaningSchedule.StartsLeftToday(now, duration, nextArrival, stay.Timezone).ToList();
        foreach (var start in left)
        {
            if (!await ServiceRequestBackupSelector.OverlapsATakenJobAsync(db, setup.SupplierOrgId!.Value, start, start.AddMinutes(duration), null, ct))
                return start;
        }

        // A supplier with several teams can take two jobs at once: the request itself has the last word.
        return left.Count > 0 ? left[0] : null;
    }

    private Task<DateTime> StartForAsync(Guid orgId, StayFacts stay, PropertyCleaningSetup? setup, CancellationToken ct) =>
        StartForAsync(db, orgId, stay, setup, ct);

    internal static async Task<DateTime> StartForAsync(AppDbContext db, Guid orgId, StayFacts stay, PropertyCleaningSetup? setup, CancellationToken ct)
    {
        var times = await AgreedStayTimes.ForBookingAsync(db, orgId, stay.BookingId, null, stay.CheckOutBy, ct);
        var start = CleaningSchedule.StartTimeOf(setup?.StartTime, stay.CheckOutBy);
        if (times.LateCheckOut && times.Departure > start)
            start = times.Departure;

        return CleaningSchedule.StartUtc(stay.CheckOutDate, start, stay.CheckOutBy, stay.Timezone);
    }

    public async Task<CleaningAutomationResult> FollowStayDatesAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.Routines))
            return new CleaningAutomationResult(CleaningAutomationOutcome.ModuleOff);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken, StayLock(bookingId));

        var cleaning = await db.StayCleanings.FirstOrDefaultAsync(c => c.OrgId == orgId && c.BookingId == bookingId, cancellationToken);
        if (cleaning is null)
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        var stay = await ReadStayAsync(orgId, bookingId, cancellationToken);
        if (stay is null || !IsDue(stay))
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        var setup = await db.PropertyCleaningSetups
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OrgId == orgId && s.PropertyId == stay.PropertyId, cancellationToken);
        var start = await StartForAsync(orgId, stay, setup, cancellationToken);
        // A cleaning asked late has a time after the one of the setup: a change that leaves the day alone must not send it back to the past.
        var askedLate = cleaning.ScheduledStartUtc > start && CleaningSchedule.HasPassed(start, cleaning.CreatedAt);
        if (start == cleaning.ScheduledStartUtc || askedLate)
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        var result = cleaning.CleanerKind == PropertyCleanerKind.Supplier
            ? await MoveRequestAsync(orgId, stay, cleaning, start, setup, cancellationToken)
            : await MoveActivityAsync(orgId, cleaning, start, cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        if (result.Outcome == CleaningAutomationOutcome.Moved && notifier != null
            && result.ServiceRequestId is { } requestId)
        {
            var request = await db.ServiceRequests.AsNoTracking().Include(r => r.Property)
                .FirstOrDefaultAsync(r => r.Id == requestId && r.OrgId == orgId, cancellationToken);
            if (request?.ScheduledStartUtc == start)
                await notifier.NotifyCleaningTimeAsync(request, TimeZoneInfo.ConvertTimeFromUtc(start, RomeCalendar.ZoneOf(stay.Timezone)), cancellationToken);
        }
        return result;
    }

    public async Task<CleaningAutomationResult> FollowStayCancellationAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.Routines))
            return new CleaningAutomationResult(CleaningAutomationOutcome.ModuleOff);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken, StayLock(bookingId));

        var cleaning = await db.StayCleanings.FirstOrDefaultAsync(c => c.OrgId == orgId && c.BookingId == bookingId, cancellationToken);
        if (cleaning is null)
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        // The event says the stay does not happen (cancelled, or marked as a no-show), but events come late and out of order: the stay is read as it is now, and what the event says is
        // done only if it is still true. A cancellation that was undone since (the stay is due again) cancels nothing.
        var stay = await ReadStayAsync(orgId, bookingId, cancellationToken);
        if (stay is not null && IsDue(stay))
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        var result = cleaning.CleanerKind == PropertyCleanerKind.Supplier
            ? await CancelRequestAsync(orgId, cleaning, cancellationToken)
            : await CancelActivityAsync(orgId, cleaning, cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        return result;
    }

    private async Task<CleaningAutomationResult> CreateRequestAsync(Guid orgId, StayFacts stay, PropertyCleaningSetup setup, CancellationToken cancellationToken)
    {
        var supplierOrgId = setup.SupplierOrgId!.Value;
        var price = setup.PriceCents!.Value;
        var start = await UsableStartAsync(orgId, stay, setup, cancellationToken)
            ?? throw new DomainRuleException(CleaningAutomationCodes.NoTimeLeft, "CleaningAutomationNoTimeLeft");
        var request = await serviceRequests.CreateAsync(
            new CreateServiceRequestCommand(
                orgId,
                SystemUserId,
                stay.PropertyId,
                stay.BookingId,
                supplierOrgId,
                ServiceCategories.Cleaning,
                ServiceRequestUrgency.Normal,
                await BookingTodoItems.ReasonAsync(db, orgId, RequestNoteKey, cancellationToken),
                ChargeToGuest: false,
                ServiceRequestRentalContext.ShortRent,
                ServiceListingId: null,
                ScheduledStartUtc: start,
                DurationMinutes: CleaningSchedule.DurationOf(setup.DurationMinutes),
                UseBackupSuppliers: null,
                LeaseContractId: null,
                AgreedAmountCents: price),
            cancellationToken);

        // Retire only unassigned placeholders after creation, in the same transaction as the stay key.
        var placeholders = await db.InternalActivities.Where(a =>
            a.OrgId == orgId && a.BookingId == stay.BookingId && a.PropertyId == stay.PropertyId
            && a.Action == null && a.ActivityType == InternalActivity.CleaningActivityType
            && a.Status == InternalActivity.StatusPending && string.IsNullOrWhiteSpace(a.StaffUserId))
            .ToListAsync(cancellationToken);
        foreach (var placeholder in placeholders)
        {
            placeholder.Status = InternalActivity.StatusCancelled;
            placeholder.ClosedBy = InternalActivity.ClosedBySystem;
        }

        await KeyAsync(orgId, stay, PropertyCleanerKind.Supplier, request.Id, null, start, cancellationToken);
        return new CleaningAutomationResult(CleaningAutomationOutcome.Created, null, ServiceRequestId: request.Id);
    }

    private async Task KeyAsync(
        Guid orgId,
        StayFacts stay,
        PropertyCleanerKind kind,
        Guid? serviceRequestId,
        Guid? internalActivityId,
        DateTime start,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        db.StayCleanings.Add(new StayCleaning
        {
            OrgId = orgId,
            BookingId = stay.BookingId,
            PropertyId = stay.PropertyId,
            CleanerKind = kind,
            ServiceRequestId = serviceRequestId,
            InternalActivityId = internalActivityId,
            ScheduledStartUtc = start,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<bool> IsAlreadyPlannedAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken)
    {
        var requested = await db.ServiceRequests
            .AsNoTracking()
            .AnyAsync(
                r => r.OrgId == orgId
                     && r.BookingId == bookingId
                     && r.Category == ServiceCategories.Cleaning
                     && r.Status != ServiceRequestStatus.Annullato
                     && r.Status != ServiceRequestStatus.Rifiutato,
                cancellationToken);

        return requested
               || await db.InternalActivities
                   .AsNoTracking()
                   .AnyAsync(
                       a => a.OrgId == orgId
                            && a.BookingId == bookingId
                            && a.Action == null
                            && a.ActivityType == InternalActivity.CleaningActivityType
                            && a.Status != InternalActivity.StatusCancelled
                            && (a.Status != InternalActivity.StatusPending || !string.IsNullOrWhiteSpace(a.StaffUserId)),
                       cancellationToken);
    }

    private async Task<CleaningAutomationResult> MoveRequestAsync(
        Guid orgId,
        StayFacts stay,
        StayCleaning cleaning,
        DateTime start,
        PropertyCleaningSetup? setup,
        CancellationToken cancellationToken)
    {
        var request = await ReadRequestAsync(orgId, cleaning, cancellationToken);

        if (request is not { Status: ServiceRequestStatus.Richiesto or ServiceRequestStatus.PresoInCarico })
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        var zone = RomeCalendar.ZoneOf(stay.Timezone);
        var late = start > CleaningSchedule.StartUtc(stay.CheckOutDate, setup?.StartTime, stay.CheckOutBy, stay.Timezone)
            && request.ScheduledStartUtc is { } old && old == cleaning.ScheduledStartUtc && start > old
            && TimeZoneInfo.ConvertTimeFromUtc(old, zone).Date == TimeZoneInfo.ConvertTimeFromUtc(start, zone).Date;
        if ((request.Status == ServiceRequestStatus.Richiesto || late)
            && request is { StartedAt: null, GroupId: null, ProposedStartUtc: null, QuoteSentAt: null })
        {
            var length = request is { ScheduledStartUtc: { } begins, ScheduledEndUtc: { } ends } && ends > begins
                ? ends - begins
                : TimeSpan.FromMinutes(CleaningSchedule.DurationOf(setup?.DurationMinutes));
            try
            {
                await serviceRequests.RescheduleAsHostAsync(request.Id, orgId, start, start + length, cancellationToken, late);
            }
            catch (DomainException ex)
            {
                DiscardPendingChanges();
                logger.LogInformation(
                    "Cleaning request {RequestId} of stay {BookingId} was not moved: {Code}",
                    request.Id, stay.BookingId, ex.Code);
                return await LeaveToTheHostAsync(orgId, stay, cleaning, request.Id, ex.Code, cancellationToken);
            }

            cleaning.ScheduledStartUtc = start;
            cleaning.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(cancellationToken);
            return new CleaningAutomationResult(CleaningAutomationOutcome.Moved, null, ServiceRequestId: request.Id);
        }

        return await LeaveToTheHostAsync(orgId, stay, cleaning, request.Id, code: null, cancellationToken);
    }

    private async Task<CleaningAutomationResult> MoveActivityAsync(Guid orgId, StayCleaning cleaning, DateTime start, CancellationToken cancellationToken)
    {
        var activity = await ReadActivityAsync(orgId, cleaning, tracked: true, cancellationToken);

        if (activity is not { Status: InternalActivity.StatusPending })
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        activity.ScheduledAt = start;
        cleaning.ScheduledStartUtc = start;
        cleaning.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        return new CleaningAutomationResult(CleaningAutomationOutcome.Moved, null, InternalActivityId: activity.Id);
    }

    private async Task<CleaningAutomationResult> CancelRequestAsync(Guid orgId, StayCleaning cleaning, CancellationToken cancellationToken)
    {
        var request = await ReadRequestAsync(orgId, cleaning, cancellationToken);

        if (request is not { Status: ServiceRequestStatus.Richiesto or ServiceRequestStatus.PresoInCarico })
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        try
        {
            await serviceRequests.CancelAsHostAsync(
                request.Id,
                orgId,
                await BookingTodoItems.ReasonAsync(db, orgId, CancelReasonKey, cancellationToken),
                cancellationToken);
        }
        catch (DomainException ex)
        {
            logger.LogInformation("Cleaning request {RequestId} of stay {BookingId} was not cancelled: {Code}", request.Id, cleaning.BookingId, ex.Code);
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged, ex.Code, ServiceRequestId: request.Id);
        }
        catch (NotFoundException)
        {
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged, ServiceRequestErrorCodes.NotFound, ServiceRequestId: request.Id);
        }

        return new CleaningAutomationResult(CleaningAutomationOutcome.Cancelled, null, ServiceRequestId: request.Id);
    }

    private async Task<CleaningAutomationResult> CancelActivityAsync(Guid orgId, StayCleaning cleaning, CancellationToken cancellationToken)
    {
        var activity = await ReadActivityAsync(orgId, cleaning, tracked: true, cancellationToken);
        if (activity is not { Status: InternalActivity.StatusPending })
            return new CleaningAutomationResult(CleaningAutomationOutcome.Unchanged);

        activity.Status = InternalActivity.StatusCancelled;
        activity.Notes = await BookingTodoItems.ReasonAsync(db, orgId, CancelReasonKey, cancellationToken);
        cleaning.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        return new CleaningAutomationResult(CleaningAutomationOutcome.Cancelled, null, InternalActivityId: activity.Id);
    }

    private async Task<CleaningAutomationResult> LeaveToTheHostAsync(
        Guid orgId,
        StayFacts stay,
        StayCleaning cleaning,
        Guid? requestId,
        string? code,
        CancellationToken cancellationToken)
    {
        await activities.CreateAsync(
            new CreateTodoRequest
            {
                Type = ActivityType.CleaningDateChanged,
                Action = ActivityAction.ReviewBooking,
                EntityType = InternalActivity.BookingEntityType,
                EntityId = stay.BookingId,
                Urgency = ActivityUrgency.High,
                PropertyId = stay.PropertyId,
                Deadline = cleaning.ScheduledStartUtc,
                Reason = await BookingTodoItems.ReasonAsync(db, orgId, DateChangedReasonKey, cancellationToken),
            },
            cancellationToken);
        await AlertAsync(orgId, stay, cleaning.ScheduledStartUtc, cancellationToken);

        return new CleaningAutomationResult(CleaningAutomationOutcome.HostToDecide, code, requestId ?? cleaning.ServiceRequestId, cleaning.InternalActivityId);
    }

    private void DiscardPendingChanges()
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
            entry.State = EntityState.Detached;
    }

    private Task<StayFacts?> ReadStayAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken) =>
        ReadStayAsync(db, orgId, bookingId, cancellationToken);

    internal static Task<StayFacts?> ReadStayAsync(AppDbContext db, Guid orgId, Guid bookingId, CancellationToken cancellationToken) =>
        (from booking in db.Bookings.AsNoTracking()
         join property in db.Properties.AsNoTracking() on booking.PropertyId equals property.Id
         where booking.Id == bookingId && booking.OrgId == orgId && property.OrgId == orgId
         select new StayFacts(
             booking.Id,
             booking.PropertyId,
             booking.Status,
             booking.NoShowAt,
             booking.CheckOutDate,
             property.Timezone,
             property.CheckOutBy,
             property.RentalMode,
             property.OwnerId,
             property.ResponsibleUserId,
             property.Currency))
        .FirstOrDefaultAsync(cancellationToken);

    internal static bool IsDue(StayFacts stay) => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(stay.Status) && stay.NoShowAt is null;

    /// <summary>
    /// The request the host follows for the cleaning, as the org owns it (never another org's, whatever id the key holds). The key points at the request the automation made, which
    /// is the primary of a group of backups when the supplier has some (SP-BKP): when a backup takes the job the primary is cancelled (<see cref="ServiceRequestGroupRole.ReplacedPrimary"/>)
    /// and the work is the backup's (<see cref="ServiceRequestGroupRole.PromotedBackup"/>), so the request to move or to cancel is the head of the group of the key's request: the
    /// promoted backup when there is one, else the primary, in the same org.
    /// </summary>
    private async Task<ServiceRequest?> ReadRequestAsync(Guid orgId, StayCleaning cleaning, CancellationToken cancellationToken)
    {
        if (cleaning.ServiceRequestId is not { } id)
            return null;

        var request = await db.ServiceRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.OrgId == orgId, cancellationToken);
        if (request?.GroupId is not { } groupId)
            return request;

        var heads = await db.ServiceRequests
            .AsNoTracking()
            .Where(r => r.OrgId == orgId
                        && r.GroupId == groupId
                        && (r.GroupRole == ServiceRequestGroupRole.Primary || r.GroupRole == ServiceRequestGroupRole.PromotedBackup))
            .ToListAsync(cancellationToken);

        return heads.FirstOrDefault(r => r.GroupRole == ServiceRequestGroupRole.PromotedBackup)
               ?? heads.FirstOrDefault(r => r.GroupRole == ServiceRequestGroupRole.Primary)
               ?? request;
    }

    private async Task<InternalActivity?> ReadActivityAsync(Guid orgId, StayCleaning cleaning, bool tracked, CancellationToken cancellationToken)
    {
        if (cleaning.InternalActivityId is not { } id)
            return null;

        var query = db.InternalActivities.Where(a => a.Id == id && a.OrgId == orgId && a.Action == null);
        return await (tracked ? query : query.AsNoTracking()).FirstOrDefaultAsync(cancellationToken);
    }

    private Task CloseCleaningDueAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken) =>
        CloseCleaningDueAsync(db, activities, orgId, bookingId, cancellationToken);

    internal static Task CloseCleaningDueAsync(
        AppDbContext db, IInternalActivityService activities, Guid orgId, Guid bookingId, CancellationToken cancellationToken) =>
        CloseStayTodosAsync(db, activities, orgId, bookingId, ActivityType.CleaningDue, InternalActivity.ClosedBySystem, cancellationToken);

    internal static async Task CloseStayTodosAsync(
        AppDbContext db,
        IInternalActivityService activities,
        Guid orgId,
        Guid bookingId,
        ActivityType type,
        string closedBy,
        CancellationToken cancellationToken)
    {
        var typeName = type.ToString();
        var open = await db.InternalActivities
            .AsNoTracking()
            .Where(a => a.OrgId == orgId
                        && a.Action != null
                        && a.CompletedAt == null
                        && a.ActivityType == typeName
                        && a.EntityType == InternalActivity.BookingEntityType
                        && a.EntityId == bookingId)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);

        foreach (var id in open)
            await activities.CloseAsync(id, closedBy, cancellationToken);
    }

    private async Task AlertAsync(Guid orgId, StayFacts stay, DateTime? deadline, CancellationToken cancellationToken)
    {
        var users = await HostNotificationAudience
            .UsersToTell(db, orgId, stay.PropertyId, stay.ResponsibleUserId, stay.OwnerId)
            .Select(u => u.Id)
            .ToListAsync(cancellationToken);

        foreach (var userId in users.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            await alertRouter.RouteAlertAsync(
                AlertType.BookingNeedsReview,
                stay.BookingId,
                PopupAlert.BookingEntityType,
                userId,
                AlertUrgency.High,
                deadline,
                cancellationToken);
        }
    }
}
