using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Cleaning.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Jobs;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// Arrival and departure of a stay (CO-08, A5-08). See <see cref="IStayLifecycleService"/> and
/// <see cref="StayLifecycleRules"/>.
/// </summary>
/// <remarks>
/// Each transition takes the advisory lock of the booking used by the cancellation and the host changes (BK-02,
/// PC-07), reads the booking again under it, checks the rules and saves in the same transaction. The Alloggiati job is
/// scheduled after the commit (idempotent per booking and guest, CO-11). The check-out reminder is not scheduled here:
/// the hourly stay-alerts job derives it from every confirmed or checked-in stay (CO-10).
/// </remarks>
public sealed class StayLifecycleService(
    AppDbContext db,
    IAlloggiatiWebService alloggiatiWebService,
    IAlloggiatiReportScheduler alloggiatiReportScheduler,
    IServiceRequestService serviceRequestService,
    ILogger<StayLifecycleService> logger,
    TimeProvider? timeProvider = null,
    IDomainEventRecorder? domainEvents = null,
    IBackgroundJobClient? backgroundJobs = null,
    IBookingFlowSettingsService? flowSettings = null,
    IPushNotificationService? pushNotifications = null,
    IConfiguration? configuration = null,
    IFeatureFlags? features = null,
    DemoBookingSite? demoSite = null) : IStayLifecycleService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// True when the police communication of the booking went or is going (NF-45): an Alloggiati attempt sending, accepted or partly accepted,
    /// or a report sent with a receipt or declared sent by the host. The no-show is refused then, and the wizard does not offer it.
    /// </summary>
    internal static async Task<bool> IsAlloggiatiSentAsync(AppDbContext db, Guid bookingId, CancellationToken cancellationToken) =>
        await db.AlloggiatiSendAttempts.AnyAsync(
            a => a.BookingId == bookingId
                 && (a.Status == AlloggiatiAttemptStatus.Sending
                     || a.Status == AlloggiatiAttemptStatus.Accepted
                     || a.Status == AlloggiatiAttemptStatus.PartiallyAccepted),
            cancellationToken)
        || await db.AlloggiatiWebReports.AnyAsync(
            r => r.BookingId == bookingId
                 && (r.Status == AlloggiatiWebStatus.Inviato || r.Status == AlloggiatiWebStatus.InviatoManualmente),
            cancellationToken);

    public async Task<Booking> MarkNoShowAsync(Guid bookingId, CancellationToken cancellationToken = default)
    {
        Booking booking;
        await using (var transaction = await LockBookingAsync(bookingId, cancellationToken))
        {
            booking = await LoadAsync(bookingId, cancellationToken);

            // Idempotent: a stay already marked keeps its first mark, and NO_SHOW is not queued again.
            if (booking.Status == BookingStatus.Confirmed && booking.NoShowAt is not null)
                return booking;

            if (await NoShowEligibility.ErrorAsync(db, booking, _clock, features, cancellationToken) is { } error)
                throw error;

            if (booking.Status == BookingStatus.CheckedIn)
            {
                booking.Status = BookingStatus.Confirmed;
                booking.ArrivedAt = null;
            }
            booking.NoShowAt = UtcNow();
            booking.UpdatedAt = UtcNow();

            await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.BookingNoShowMarked, booking, BookingEventOrigin.Host, cancellationToken);
            await SaveAsync(transaction, cancellationToken);
        }

        QueueOctorateNoShow(booking);
        logger.LogInformation("Booking {BookingId} marked as a no-show by the host", booking.Id);
        return booking;
    }

    public Task<StayArrivalResult> RegisterArrivalAsync(Guid bookingId, CancellationToken cancellationToken = default) =>
        RegisterArrivalAsync(bookingId, BookingEventOrigin.Host, cancellationToken);

    public async Task<StayArrivalResult?> RegisterArrivalAutomaticallyAsync(Guid bookingId, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await RegisterArrivalAsync(bookingId, BookingEventOrigin.System, cancellationToken);
            PushFlowStep(result.Booking, BookingFlowAutomaticStep.Arrival);
            return result;
        }
        catch (DomainException ex)
        {
            logger.LogInformation("Automatic arrival of booking {BookingId} not registered: {Code}", bookingId, ex.Code);
            return null;
        }
    }

    private async Task<StayArrivalResult> RegisterArrivalAsync(Guid bookingId, BookingEventOrigin origin, CancellationToken cancellationToken)
    {
        Booking booking;
        await using (var transaction = await LockBookingAsync(bookingId, cancellationToken))
        {
            booking = await LoadAsync(bookingId, cancellationToken);
            var today = await TransitionDayAsync(booking, origin, BookingFlowAutomaticStep.Arrival, cancellationToken);
            if (StayLifecycleRules.ArrivalError(booking, today) is { } error)
                throw error;

            if (origin == BookingEventOrigin.System && booking.NoShowAt is not null)
                throw new DomainConflictException(BookingErrorCodes.NotConfirmed, "BookingArrivalNotConfirmed");

            await MarkArrivedAsync(booking, today, origin, cancellationToken);
            await SaveAsync(transaction, cancellationToken);
        }

        await ScheduleAlloggiatiAsync(booking.Id);
        var guestDataComplete = await alloggiatiWebService.IsStayDataCompleteAsync(booking.Id);
        logger.LogInformation(
            "Arrival of booking {BookingId} registered by the {Origin} (guest data complete: {GuestDataComplete})",
            booking.Id,
            origin == BookingEventOrigin.System ? "booking flow" : "host",
            guestDataComplete);
        return new StayArrivalResult(booking, guestDataComplete);
    }

    public async Task<Booking> StartCheckOutAsync(
        Guid bookingId,
        bool registerArrival,
        CancellationToken cancellationToken = default)
    {
        Booking booking;
        bool arrivalRegistered;
        await using (var transaction = await LockBookingAsync(bookingId, cancellationToken))
        {
            booking = await LoadAsync(bookingId, cancellationToken);
            var today = _clock.TodayInRome();
            if (StayLifecycleRules.CheckOutError(booking, today, registerArrival) is { } error)
                throw error;

            arrivalRegistered = booking.Status == BookingStatus.Confirmed;
            if (arrivalRegistered)
                await MarkArrivedAsync(booking, today, BookingEventOrigin.Host, cancellationToken);

            booking.CheckoutWizardStartedAt ??= UtcNow();
            booking.UpdatedAt = UtcNow();
            await LoadOrCreateCheckoutAsync(booking, cancellationToken);
            await SaveAsync(transaction, cancellationToken);
        }

        if (arrivalRegistered)
        {
            await ScheduleAlloggiatiAsync(booking.Id);
            logger.LogInformation("Arrival of booking {BookingId} registered with the start of the check-out", booking.Id);
        }

        return booking;
    }

    public Task<Booking> CheckOutAsync(
        Guid bookingId,
        StayCheckOut checkOut,
        CancellationToken cancellationToken = default) =>
        CheckOutAsync(bookingId, checkOut, BookingEventOrigin.Host, cancellationToken);

    public async Task<Booking?> CheckOutAutomaticallyAsync(Guid bookingId, bool registerArrival, CancellationToken cancellationToken = default)
    {
        try
        {
            var booking = await CheckOutAsync(bookingId, new StayCheckOut(registerArrival), BookingEventOrigin.System, cancellationToken);
            PushFlowStep(booking, BookingFlowAutomaticStep.Departure);
            return booking;
        }
        catch (DomainException ex)
        {
            logger.LogInformation("Automatic departure of booking {BookingId} not registered: {Code}", bookingId, ex.Code);
            return null;
        }
    }

    public async Task<StayCheckout?> DeclarePropertyReadyAutomaticallyAsync(Guid bookingId, CancellationToken cancellationToken = default)
    {
        Booking booking;
        StayCheckout record;
        await using (var transaction = await LockBookingAsync(bookingId, cancellationToken))
        {
            booking = await LoadAsync(bookingId, cancellationToken);
            if (booking.Status != BookingStatus.CheckedOut || flowSettings is null)
                return null;

            var flow = await flowSettings.GetAsync(booking.OrgId, cancellationToken);
            if (!flow.DeclaresReadyWhenCleaningDone)
                return null;

            record = await LoadOrCreateCheckoutAsync(booking, cancellationToken);
            if (record.PropertyReadyAt is not null || record.PropertyReady == false)
                return record;

            record.PropertyReady = true;
            record.PropertyReadyAt = UtcNow();
            record.CurrentStep = CheckoutWizardStep.PropertyReady;
            record.UpdatedAt = UtcNow();

            await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.PropertyReadyDeclared, booking, BookingEventOrigin.System, cancellationToken);
            await SaveAsync(transaction, cancellationToken);
        }

        logger.LogInformation("Property of booking {BookingId} declared ready by the booking flow: the cleaning is done", bookingId);
        PushFlowStep(booking, BookingFlowAutomaticStep.PropertyReady);
        return record;
    }

    private async Task<Booking> CheckOutAsync(
        Guid bookingId,
        StayCheckOut checkOut,
        BookingEventOrigin origin,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checkOut);

        Booking booking;
        bool arrivalRegistered;
        await using (var transaction = await LockBookingAsync(bookingId, cancellationToken))
        {
            booking = await LoadAsync(bookingId, cancellationToken);
            var today = await TransitionDayAsync(booking, origin, BookingFlowAutomaticStep.Departure, cancellationToken);
            if (StayLifecycleRules.CheckOutError(booking, today, checkOut.RegisterArrival) is { } error)
                throw error;

            if (checkOut.Wizard is not null && booking.CheckoutWizardStartedAt is null)
                throw new DomainConflictException(BookingErrorCodes.CheckoutWizardNotStarted, "CheckoutWizardNotStarted");

            if (origin == BookingEventOrigin.System && booking.NoShowAt is not null)
                throw new DomainConflictException(BookingErrorCodes.NotCheckedIn, "BookingNotCheckedIn");

            arrivalRegistered = booking.Status == BookingStatus.Confirmed;
            if (arrivalRegistered)
                await MarkArrivedAsync(booking, today, origin, cancellationToken);

            var turnoverRequest = checkOut.Turnover is null
                ? null
                : await CreateTurnoverRequestAsync(booking, checkOut.Turnover, cancellationToken);

            booking.Status = BookingStatus.CheckedOut;
            booking.CheckedOutAt = UtcNow();
            booking.UpdatedAt = UtcNow();
            var record = await LoadOrCreateCheckoutAsync(booking, cancellationToken);
            CloseCheckout(record, checkOut, turnoverRequest);

            var readyByFlow = record.PropertyReadyAt is null
                && checkOut.Wizard is null
                && record.PropertyReady != false
                && await IsReadyAtCheckOutAsync(booking, cancellationToken);
            if (readyByFlow)
            {
                record.PropertyReady = true;
                record.PropertyReadyAt = UtcNow();
                record.CurrentStep = CheckoutWizardStep.PropertyReady;
            }

            // The check-out, and the property declared ready at the same time when the wizard or the flow says so: saved with the check-out.
            await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.CheckOutCompleted, booking, origin, cancellationToken);
            if (record.PropertyReadyAt is not null)
                await BookingEvents.RecordAsync(
                    domainEvents, db, DomainEventType.PropertyReadyDeclared, booking, readyByFlow ? BookingEventOrigin.System : origin, cancellationToken);
            await SaveAsync(transaction, cancellationToken);
        }

        logger.LogInformation(
            "Booking {BookingId} checked out by the {Origin} (arrival registered with the check-out: {ArrivalRegistered})",
            booking.Id,
            origin == BookingEventOrigin.System ? "booking flow" : "host",
            arrivalRegistered);
        return booking;
    }

    public async Task<StayCheckout> SaveCheckoutProgressAsync(
        Guid bookingId,
        StayCheckoutProgress progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var skipped = progress.CleaningChoice == CheckoutCleaningChoice.Skip;
        var category = skipped || string.IsNullOrWhiteSpace(progress.CleaningCategory)
            ? null
            : ServiceCategories.Require(progress.CleaningCategory);

        StayCheckout record;
        await using (var transaction = await LockBookingAsync(bookingId, cancellationToken))
        {
            var booking = await LoadAsync(bookingId, cancellationToken);
            if (booking.Status == BookingStatus.CheckedOut)
                throw new DomainConflictException(BookingErrorCodes.AlreadyCheckedOut, "BookingAlreadyCheckedOut");
            if (booking.CheckoutWizardStartedAt is null || booking.Status != BookingStatus.CheckedIn)
                throw new DomainConflictException(BookingErrorCodes.CheckoutWizardNotStarted, "CheckoutWizardNotStarted");

            record = await LoadOrCreateCheckoutAsync(booking, cancellationToken);
            record.CurrentStep = progress.CurrentStep;
            record.DepartureConfirmed = progress.DepartureConfirmed;
            record.DepartureConfirmedAt = progress.DepartureConfirmed ? record.DepartureConfirmedAt ?? UtcNow() : null;
            record.CleaningChoice = progress.CleaningChoice;
            record.CleaningSupplierOrgId = skipped ? null : progress.CleaningSupplierOrgId;
            record.CleaningCategory = category;
            record.CleaningNotes = skipped ? null : Trimmed(progress.CleaningNotes);
            record.TouristTaxCollection = progress.TouristTaxCollection;
            record.TouristTaxNotDueReason = NotDueReasonOf(progress.TouristTaxCollection, progress.TouristTaxNotDueReason);
            record.PropertyReady = progress.PropertyReady;
            record.PropertyNotes = Trimmed(progress.PropertyNotes);
            record.UpdatedAt = UtcNow();
            await SaveAsync(transaction, cancellationToken);
        }

        return record;
    }

    public async Task<StayCheckout> ConfirmPropertyReadyAsync(
        Guid bookingId,
        string? notes,
        CancellationToken cancellationToken = default)
    {
        StayCheckout record;
        await using (var transaction = await LockBookingAsync(bookingId, cancellationToken))
        {
            var booking = await LoadAsync(bookingId, cancellationToken);
            if (booking.Status != BookingStatus.CheckedOut)
                throw new DomainConflictException(BookingErrorCodes.CheckoutNotCompleted, "CheckoutNotCompleted");

            record = await LoadOrCreateCheckoutAsync(booking, cancellationToken);
            if (record.PropertyReadyAt is not null)
                return record;

            record.PropertyReady = true;
            record.PropertyReadyAt = UtcNow();
            if (Trimmed(notes) is { } trimmed)
                record.PropertyNotes = trimmed;
            record.CurrentStep = CheckoutWizardStep.PropertyReady;
            record.UpdatedAt = UtcNow();

            await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.PropertyReadyDeclared, booking, BookingEventOrigin.Host, cancellationToken);
            await SaveAsync(transaction, cancellationToken);
        }

        logger.LogInformation("Property of booking {BookingId} declared ready after the check-out", bookingId);
        return record;
    }

    private void CloseCheckout(StayCheckout record, StayCheckOut checkOut, ServiceRequest? turnoverRequest)
    {
        var now = UtcNow();
        record.CompletedAt = now;
        record.UpdatedAt = now;

        if (turnoverRequest is not null && checkOut.Turnover is { } turnover)
        {
            record.CleaningChoice = CheckoutCleaningChoice.Request;
            record.CleaningSupplierOrgId = turnover.SupplierOrgId;
            record.CleaningCategory = turnoverRequest.Category;
            record.CleaningNotes = Trimmed(turnover.Notes);
            record.CleaningRequestId = turnoverRequest.Id;
        }

        if (checkOut.Wizard is not { } wizard)
            return;

        record.DepartureConfirmed = true;
        record.DepartureConfirmedAt ??= now;
        record.CurrentStep = CheckoutWizardStep.PropertyReady;
        if (turnoverRequest is null)
        {
            record.CleaningChoice = wizard.CleaningSkipped ? CheckoutCleaningChoice.Skip : null;
            record.CleaningSupplierOrgId = null;
            record.CleaningCategory = null;
            record.CleaningNotes = null;
        }

        record.TouristTaxCollection = wizard.TouristTaxCollection;
        record.TouristTaxNotDueReason = NotDueReasonOf(wizard.TouristTaxCollection, wizard.TouristTaxNotDueReason);
        record.PropertyReady = wizard.PropertyReady;
        record.PropertyNotes = Trimmed(wizard.PropertyNotes);
        record.PropertyReadyAt = wizard.PropertyReady ? now : null;
    }

    private static TouristTaxNotDueReason? NotDueReasonOf(TouristTaxCollection? collection, TouristTaxNotDueReason? reason) =>
        collection == TouristTaxCollection.NotDue ? reason : null;

    private async Task<StayCheckout> LoadOrCreateCheckoutAsync(Booking booking, CancellationToken cancellationToken)
    {
        var record = await db.StayCheckouts.FirstOrDefaultAsync(c => c.BookingId == booking.Id, cancellationToken);
        if (record is not null)
        {
            // Tracked since an earlier read of this context: the committed row may have changed before the lock.
            await db.Entry(record).ReloadAsync(cancellationToken);
            return record;
        }

        var now = UtcNow();
        record = new StayCheckout
        {
            BookingId = booking.Id,
            OrgId = booking.OrgId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.StayCheckouts.Add(record);
        return record;
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Checked in now. The arrival instant is recorded only on the check-in day: registered later, the real arrival time
    /// is unknown, and the Alloggiati term keeps running from the start of the check-in day (never later than the legal
    /// one, <see cref="Casazen.Core.Regulatory.AlloggiatiTerms"/>).
    /// </summary>
    private async Task MarkArrivedAsync(Booking booking, DateTime todayInRome, BookingEventOrigin origin, CancellationToken cancellationToken)
    {
        await EnsureArrivalAllowedAsync(booking, origin, cancellationToken);
        booking.Status = BookingStatus.CheckedIn;

        booking.NoShowAt = null;
        if (booking.ArrivedAt is null && booking.CheckInDate.Date == todayInRome.Date)
            booking.ArrivedAt = UtcNow();
        booking.UpdatedAt = UtcNow();

        await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.CheckInCompleted, booking, origin, cancellationToken);
    }

    private async Task EnsureArrivalAllowedAsync(Booking booking, BookingEventOrigin origin, CancellationToken ct)
    {
        await db.Entry(booking.Property).ReloadAsync(ct);
        var times = await AgreedStayTimes.ForBookingAsync(db, booking.OrgId, booking.Id,
            booking.Property.CheckInFrom, booking.Property.CheckOutBy, ct);
        var now = UtcNow();
        if (now < times.RegistrationUtc(booking.CheckInDate, booking.Property.Timezone, booking.ExpectedArrivalTime))
            throw new DomainRuleException(BookingErrorCodes.ArrivalTooEarly, "BookingArrivalBeforeTime",
                times.RegistrationTime(booking.ExpectedArrivalTime).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));

        // A scheduled time or a released door code is not proof of check-in. This also covers
        // arrivals registered together with checkout, under the same booking lock.
        if (features?.IsEnabled(FeatureFlags.CheckInIdentityVerification) == true &&
            await CommercialModuleAccess.HasAsync(db, booking.OrgId, "identification", configuration, ct))
        {
            var last = await db.BiometricVerificationLogs.AsNoTracking()
                .Where(l => l.OrgId == booking.OrgId && l.BookingId == booking.Id)
                .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
                .Select(l => new { l.GuestId, l.Outcome }).FirstOrDefaultAsync(ct);
            // A host can still receive guests in person where identity is optional (StayJourneyService).
            // A scheduled arrival has no such witness. Never override an existing review or rejection.
            var needsApproval = origin == BookingEventOrigin.System || last is not null ||
                demoSite?.Includes(booking.OrgId, booking.PropertyId) == true ||
                await db.BiometricSettings.AsNoTracking().AnyAsync(s => s.OrgId == booking.OrgId && s.Enabled, ct) ||
                await db.GuestCheckInSessions.AsNoTracking().AnyAsync(s => s.OrgId == booking.OrgId &&
                    s.BookingId == booking.Id && s.IdentityChoice == Casazen.Core.Identity.IdentityChoices.Automatic, ct);
            if (needsApproval)
            {
                var completed = await db.GuestCheckInSessions.AsNoTracking()
                    .AnyAsync(s => s.OrgId == booking.OrgId && s.BookingId == booking.Id &&
                        (s.Status == GuestCheckInSessionStatus.Completo || s.Status == GuestCheckInSessionStatus.AlloggiatiInviato), ct);
                if (!completed || await db.StayGuests.CountAsync(g => g.OrgId == booking.OrgId && g.BookingId == booking.Id, ct) < booking.NumberOfGuests ||
                    !await alloggiatiWebService.IsStayDataCompleteAsync(booking.Id))
                    throw new DomainConflictException(BookingErrorCodes.CheckInPending, "BookingCheckInPending");

                if (last is null || last.GuestId != booking.GuestId || last.Outcome != BiometricOutcome.Accept)
                    throw new DomainConflictException(BookingErrorCodes.IdentityPending, "BookingIdentityPending");
            }
        }

        var codeUpdatedAt = await db.PropertyAccessCodes
            .Where(c => c.OrgId == booking.OrgId && c.PropertyId == booking.PropertyId)
            .Select(c => (DateTime?)c.UpdatedAt).SingleOrDefaultAsync(ct);
        if (codeUpdatedAt is not { } updated)
            return;

        // Operator approval alone can precede delivery. Only accept a release of the current code.
        if (!await db.AccessCodeReleaseLogs.AnyAsync(r => r.OrgId == booking.OrgId && r.BookingId == booking.Id &&
            r.Channel != AccessCodeReleaseChannels.Operator && r.ReleasedAt >= updated && r.ReleasedAt <= now, ct))
            throw new DomainConflictException(BookingErrorCodes.AccessCodePending, "BookingAccessCodePending");

        if (origin == BookingEventOrigin.System)
            throw new DomainConflictException(BookingErrorCodes.ArrivalNotRegistered, "BookingArrivalNotRegistered");
    }

    private async Task<bool> IsReadyAtCheckOutAsync(Booking booking, CancellationToken cancellationToken)
    {
        if (flowSettings is null)
            return false;

        var flow = await flowSettings.GetAsync(booking.OrgId, cancellationToken);
        if (flow.DeclaresReadyAtCheckOut)
            return true;

        return flow.DeclaresReadyWhenCleaningDone && await StayCleaningState.IsDoneAsync(db, booking.OrgId, booking.Id, cancellationToken);
    }

    private void PushFlowStep(Booking booking, BookingFlowAutomaticStep step) =>
        BookingFlowLiveRefresh.Tell(pushNotifications, booking.Id, booking.Property?.Name, step, logger);

    private async Task SaveAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Idempotent per booking and guest: when the guest portal already scheduled the report, nothing is queued again.
    /// The arrival is already saved: a failure is logged, and from the arrival day the booking shows "to send manually"
    /// anyway (derived status, CO-11), so the host is never told it was sent.
    /// </summary>
    private async Task ScheduleAlloggiatiAsync(Guid bookingId)
    {
        try
        {
            await alloggiatiReportScheduler.EnsureScheduledAsync(bookingId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Alloggiati report of booking {BookingId} could not be scheduled at the arrival", bookingId);
        }
    }

    private async Task<ServiceRequest> CreateTurnoverRequestAsync(
        Booking booking,
        StayTurnoverRequest turnover,
        CancellationToken cancellationToken)
    {
        if (!await CommercialModuleAccess.HasAsync(db, booking.OrgId, "operations", configuration, cancellationToken))
            throw new DomainForbiddenException("commercial_module_required", "WorkspaceModuleRequired");

        var category = string.IsNullOrWhiteSpace(turnover.Category) ? ServiceCategories.Cleaning : turnover.Category;
        var proposal = category == ServiceCategories.Cleaning
            ? await CheckoutCleaningProposalAsync(booking, cancellationToken)
            : null;
        var usual = proposal?.SupplierOrgId == turnover.SupplierOrgId ? proposal : null;

        try
        {
            return await serviceRequestService.CreateAsync(new CreateServiceRequestCommand(
                booking.OrgId,
                turnover.UserId,
                booking.PropertyId,
                booking.Id,
                turnover.SupplierOrgId,
                category,
                ServiceRequestUrgency.Normal,
                turnover.Notes,
                ChargeToGuest: false,
                ScheduledStartUtc: usual?.StartsAtUtc,
                DurationMinutes: usual?.StartsAtUtc is null ? null : usual.DurationMinutes,
                AgreedAmountCents: usual?.PriceCents), cancellationToken);
        }
        catch (Exception ex) when (ex is NotFoundException
            or DomainRuleException { Code: ServiceRequestErrorCodes.SupplierInactive or ServiceRequestErrorCodes.SupplierOutsideComune })
        {
            logger.LogWarning(
                ex,
                "Turnover request of booking {BookingId} to supplier {SupplierOrgId} refused at check-out",
                booking.Id,
                turnover.SupplierOrgId);
            throw new DomainRuleException(BookingErrorCodes.TurnoverRequestInvalid, "CheckoutServiceRequestInvalid");
        }
    }

    public async Task<CheckoutCleaningProposal?> ProposeCleaningAsync(Guid bookingId, CancellationToken cancellationToken = default)
    {
        var booking = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, cancellationToken);
        return booking is null ? null : await CheckoutCleaningProposalAsync(booking, cancellationToken);
    }

    private async Task<CheckoutCleaningProposal?> CheckoutCleaningProposalAsync(Booking booking, CancellationToken cancellationToken)
    {
        if (features?.IsEnabled(FeatureFlags.CheckoutOnePage) != true)
            return null;

        return await CheckoutCleaningProposalReader.ReadAsync(db, serviceRequestService, booking, UtcNow(), cancellationToken);
    }

    /// <summary>
    /// After the commit, a booking on Octorate gets <c>NO_SHOW</c> through <see cref="OctorateStayStateJob"/> (which writes nothing for a booking
    /// that is not mirrored). The no-show is saved: a failure to queue is logged and never undoes it.
    /// </summary>
    private void QueueOctorateNoShow(Booking booking)
    {
        if (backgroundJobs is null || string.IsNullOrWhiteSpace(booking.OctorateReservationId))
            return;

        var orgId = booking.OrgId;
        var id = booking.Id;
        try
        {
            backgroundJobs.Enqueue<OctorateStayStateJob>(job => job.RunAsync(orgId, id, OctorateStayState.NoShow, CancellationToken.None));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The no-show of booking {BookingId} could not be queued for Octorate", id);
        }
    }

    private Task<IDbContextTransaction?> LockBookingAsync(Guid bookingId, CancellationToken cancellationToken) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db,
            cancellationToken,
            (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.ToString("N")));

    /// <summary>
    /// The booking as committed now, under the lock. The context may already track it (the controller read it for the
    /// authorization, before the lock): a query does not refresh a tracked entity, so it is reloaded, otherwise two
    /// transitions sent together would both see the old status.
    /// </summary>
    private async Task<Booking> LoadAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var booking = await db.Bookings
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .FirstOrDefaultAsync(b => b.Id == bookingId, cancellationToken)
            ?? throw new NotFoundException($"Booking {bookingId} not found") { Code = "booking_not_found", MessageKey = "BookingNotFound" };
        await db.Entry(booking).ReloadAsync(cancellationToken);
        return booking;
    }

    private async Task<DateTime> TransitionDayAsync(Booking booking, BookingEventOrigin origin, BookingFlowAutomaticStep step, CancellationToken ct)
    {
        if (origin != BookingEventOrigin.System)
            return _clock.TodayInRome();

        // The guest may have secured a late departure since the job selected this stay. Recheck under the booking lock.
        await db.Entry(booking.Property).ReloadAsync(ct);
        var times = await AgreedStayTimes.ForBookingAsync(db, booking.OrgId, booking.Id,
            booking.Property.CheckInFrom, booking.Property.CheckOutBy, ct);
        if (features?.IsEnabled(FeatureFlags.BookingFlowAgreedTimes) != true &&
            !(step == BookingFlowAutomaticStep.Arrival ? times.EarlyCheckIn : times.LateCheckOut))
            return _clock.TodayInRome();

        var flow = flowSettings is null ? null : await flowSettings.GetAsync(booking.OrgId, ct);
        var now = UtcNow();
        var zone = booking.Property.Timezone;
        if (step == BookingFlowAutomaticStep.Arrival &&
            (flow?.RegistersArrival != true || times.ArrivalUtc(booking.CheckInDate, zone) > now))
            throw new DomainConflictException(BookingErrorCodes.NotConfirmed, "BookingArrivalNotConfirmed");
        if (step == BookingFlowAutomaticStep.Departure &&
            (flow?.RegistersDeparture != true || times.DepartureUtc(booking.CheckOutDate, zone) > now ||
             (booking.Status == BookingStatus.Confirmed && !flow.RegistersArrival)))
            throw new DomainConflictException(BookingErrorCodes.NotCheckedIn, "BookingNotCheckedIn");

        return TimeZoneInfo.ConvertTimeFromUtc(now, RomeCalendar.ZoneOf(zone)).Date;
    }

    private DateTime UtcNow() => _clock.GetUtcNow().UtcDateTime;
}
