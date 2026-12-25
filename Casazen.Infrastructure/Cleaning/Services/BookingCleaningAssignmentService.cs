using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.ServiceRequests.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Cleaning.Services;

public sealed class BookingCleaningAssignmentService(
    AppDbContext db,
    IServiceRequestService serviceRequests,
    IServiceRequestInterventionActions interventions,
    ISupplierService suppliers,
    IInternalActivityService activities,
    IFeatureFlags featureFlags,
    ISupplierAgendaService agenda,
    TimeProvider timeProvider,
    ILogger<BookingCleaningAssignmentService> logger) : IBookingCleaningAssignmentService
{
    public async Task<BookingCleaningOptions> GetOptionsAsync(
        Guid orgId, Guid bookingId, CancellationToken cancellationToken = default, DateTime? localStart = null)
    {
        var stay = await BookingCleaningReader.StayAsync(db, orgId, bookingId, cancellationToken);
        var property = await db.Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .FirstAsync(p => p.Id == stay.PropertyId && p.OrgId == orgId, cancellationToken);
        var setup = await BookingCleaningReader.ActiveSetupAsync(db, orgId, stay.PropertyId, cancellationToken);
        var defaultSupplier = setup?.SupplierOrgId;

        var choices = await suppliers.GetActiveForPropertyAsync(
            orgId, property.Id, [ComuneTarget.ForProperty(property)], ServiceCategories.Cleaning, cancellationToken);
        var own = await db.TrustedSuppliers
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(t => t.OrgId == orgId && (t.AssignedPropertyIds.Count == 0 || t.AssignedPropertyIds.Contains(property.Id)))
            .Select(t => t.SupplierOrgId)
            .ToHashSetAsync(cancellationToken);

        var candidates = choices.Suppliers
            .Select(sp => new BookingCleaningCandidate(sp.OrgId, sp.LegalName, own.Contains(sp.OrgId), sp.OrgId == defaultSupplier, AgreedPriceOf(setup, sp.OrgId)))
            .OrderByDescending(c => c.IsDefault)
            .ThenByDescending(c => c.Own)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c.SupplierOrgId)
            .ToList();

        var current = await BookingCleaningReader.CurrentAsync(db, orgId, bookingId, cancellationToken);
        var duration = CleaningSchedule.DurationOf(setup?.DurationMinutes);
        var zone = RomeCalendar.ZoneOf(stay.Timezone);
        var suggested = await CleaningAutomationService.StartForAsync(db, orgId, stay, setup, cancellationToken);
        if (featureFlags.IsEnabled(FeatureFlags.DashboardTodayCards))
        {
            var start = localStart is { } asked ? BookingCleaningReader.ToUtc(asked, zone) : suggested;
            for (var i = 0; i < candidates.Count; i++)
                candidates[i] = await WithAvailabilityAsync(candidates[i], start, duration, zone, current?.ServiceRequestId, cancellationToken);
        }

        return new BookingCleaningOptions(
            bookingId,
            stay.PropertyId,
            stay.CheckOutDate,
            current is null ? null : await BookingCleaningReader.StateAsync(db, current.ServiceRequestId, current.Status, current.SupplierOrgId, cancellationToken),
            candidates,
            TimeZoneInfo.ConvertTimeFromUtc(suggested, zone),
            duration,
            StayCurrency.Normalize(stay.Currency));
    }

    public async Task<BookingCleaningAssignment> AssignAsync(
        Guid orgId,
        Guid bookingId,
        Guid supplierOrgId,
        string userId,
        CancellationToken cancellationToken = default,
        BookingCleaningDetails? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var stay = await BookingCleaningReader.StayAsync(db, orgId, bookingId, cancellationToken);
        if (!CleaningAutomationService.IsDue(stay))
            throw new DomainRuleException(BookingCleaningAssignRules.StayNotDue, BookingCleaningAssignRules.StayNotDueMessageKey);

        var askedStart = details?.LocalStart is { } localStart
            ? BookingCleaningReader.FutureStart(localStart, RomeCalendar.ZoneOf(stay.Timezone), timeProvider)
            : (DateTime?)null;

        BookingCleaningAssignOutcome outcome;
        ServiceRequest? changed = null;
        BookingCleaningCurrent? current;

        // The lock of the automatic cleaning of the stay: a double click, a second tab or the routine at check-out wait for this call and
        // then find the cleaning it made, so a departure never gets two.
        await using (var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
                         db, cancellationToken, CleaningAutomationService.StayLock(bookingId)))
        {
            current = await BookingCleaningReader.CurrentAsync(db, orgId, bookingId, cancellationToken);
            var decision = BookingCleaningAssignRules.Decide(
                current, supplierOrgId, featureFlags.IsEnabled(FeatureFlags.InterventionPayer));

            switch (decision.Step)
            {
                case BookingCleaningAssignStep.Unchanged:
                    outcome = BookingCleaningAssignOutcome.Unchanged;
                    break;
                case BookingCleaningAssignStep.Refuse:
                    throw new DomainConflictException(decision.Code!, BookingCleaningAssignRules.AlreadyAssignedMessageKey);
                case BookingCleaningAssignStep.Reassign:
                    changed = await interventions.ReassignAsync(current!.ServiceRequestId, orgId, supplierOrgId, userId, cancellationToken);
                    outcome = BookingCleaningAssignOutcome.Reassigned;
                    break;
                default:
                    changed = await CreateAsync(orgId, stay, supplierOrgId, userId, askedStart, details, cancellationToken);
                    outcome = BookingCleaningAssignOutcome.Created;
                    break;
            }

            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
        }

        if (outcome == BookingCleaningAssignOutcome.Created)
            await CleaningAutomationService.CloseCleaningDueAsync(db, activities, orgId, bookingId, cancellationToken);

        logger.LogInformation(
            "Cleaning of stay {BookingId} of org {OrgId} assigned to supplier {SupplierOrgId} by {UserId}: {Outcome}",
            bookingId, orgId, supplierOrgId, userId, outcome);

        var state = changed is null
            ? await BookingCleaningReader.StateAsync(db, current!.ServiceRequestId, current.Status, current.SupplierOrgId, cancellationToken)
            : await BookingCleaningReader.StateAsync(db, changed.Id, changed.Status, changed.SupplierOrgId, cancellationToken);
        return new BookingCleaningAssignment(outcome, state);
    }

    private async Task<ServiceRequest> CreateAsync(
        Guid orgId,
        CleaningAutomationService.StayFacts stay,
        Guid supplierOrgId,
        string userId,
        DateTime? askedStart,
        BookingCleaningDetails? details,
        CancellationToken cancellationToken)
    {
        var setup = await BookingCleaningReader.ActiveSetupAsync(db, orgId, stay.PropertyId, cancellationToken);
        var start = askedStart ?? await CleaningAutomationService.StartForAsync(db, orgId, stay, setup, cancellationToken);

        // The agreed price of the setup is the one of its supplier: another supplier answers with its own.
        var agreed = AgreedPriceOf(setup, supplierOrgId);
        var notes = !string.IsNullOrWhiteSpace(details?.Notes) ? details.Notes.Trim()
            : agreed is null ? null
            : await BookingTodoItems.ReasonAsync(db, orgId, CleaningAutomationService.RequestNoteKey, cancellationToken);

        return await serviceRequests.CreateAsync(
            new CreateServiceRequestCommand(
                orgId,
                userId,
                stay.PropertyId,
                stay.BookingId,
                supplierOrgId,
                ServiceCategories.Cleaning,
                ServiceRequestUrgency.Normal,
                notes,
                ChargeToGuest: false,
                ServiceRequestRentalContext.ShortRent,
                ServiceListingId: null,
                ScheduledStartUtc: start,
                DurationMinutes: CleaningSchedule.DurationOf(setup?.DurationMinutes),
                UseBackupSuppliers: null,
                LeaseContractId: null,
                AgreedAmountCents: agreed,
                Kind: details is { AskPrice: true } && agreed is null ? ServiceRequestKind.Quote : ServiceRequestKind.Standard),
            cancellationToken);
    }

    private static int? AgreedPriceOf(PropertyCleaningSetup? setup, Guid supplierOrgId) =>
        setup is { SupplierOrgId: { } setupSupplier, PriceCents: { } price } && setupSupplier == supplierOrgId ? price : null;

    private async Task<BookingCleaningCandidate> WithAvailabilityAsync(
        BookingCleaningCandidate candidate,
        DateTime start,
        int durationMinutes,
        TimeZoneInfo zone,
        Guid? exceptRequestId,
        CancellationToken cancellationToken)
    {
        var freeFrom = await BookingCleaningReader.FreeFromAsync(
            agenda, candidate.SupplierOrgId, start, durationMinutes, exceptRequestId, cancellationToken);
        return candidate with
        {
            Free = freeFrom == start,
            FreeFrom = freeFrom is { } at ? TimeZoneInfo.ConvertTimeFromUtc(at, zone) : null,
        };
    }
}
