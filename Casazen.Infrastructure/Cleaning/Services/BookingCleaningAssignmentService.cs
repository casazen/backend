using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.ServiceRequests.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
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
    ILogger<BookingCleaningAssignmentService> logger) : IBookingCleaningAssignmentService
{
    public async Task<BookingCleaningOptions> GetOptionsAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken = default)
    {
        var stay = await ReadStayOrThrowAsync(orgId, bookingId, cancellationToken);
        var property = await db.Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .FirstAsync(p => p.Id == stay.PropertyId && p.OrgId == orgId, cancellationToken);
        var defaultSupplier = (await ActiveSetupAsync(orgId, stay.PropertyId, cancellationToken))?.SupplierOrgId;

        var choices = await suppliers.GetActiveForPropertyAsync(
            orgId, property.Id, [ComuneTarget.ForProperty(property)], ServiceCategories.Cleaning, cancellationToken);
        var own = await db.TrustedSuppliers
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(t => t.OrgId == orgId && (t.AssignedPropertyIds.Count == 0 || t.AssignedPropertyIds.Contains(property.Id)))
            .Select(t => t.SupplierOrgId)
            .ToHashSetAsync(cancellationToken);

        var candidates = choices.Suppliers
            .Select(sp => new BookingCleaningCandidate(sp.OrgId, sp.LegalName, own.Contains(sp.OrgId), sp.OrgId == defaultSupplier))
            .OrderByDescending(c => c.IsDefault)
            .ThenByDescending(c => c.Own)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c.SupplierOrgId)
            .ToList();

        var current = await ReadCurrentAsync(orgId, bookingId, cancellationToken);
        return new BookingCleaningOptions(
            bookingId,
            stay.PropertyId,
            stay.CheckOutDate,
            current is null ? null : await StateAsync(current.ServiceRequestId, current.Status, current.SupplierOrgId, cancellationToken),
            candidates);
    }

    public async Task<BookingCleaningAssignment> AssignAsync(
        Guid orgId, Guid bookingId, Guid supplierOrgId, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var stay = await ReadStayOrThrowAsync(orgId, bookingId, cancellationToken);
        if (!CleaningAutomationService.IsDue(stay))
            throw new DomainRuleException(BookingCleaningAssignRules.StayNotDue, BookingCleaningAssignRules.StayNotDueMessageKey);

        BookingCleaningAssignOutcome outcome;
        ServiceRequest? changed = null;
        BookingCleaningCurrent? current;

        // The lock of the automatic cleaning of the stay: a double click, a second tab or the routine at check-out wait for this call and
        // then find the cleaning it made, so a departure never gets two.
        await using (var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
                         db, cancellationToken, CleaningAutomationService.StayLock(bookingId)))
        {
            current = await ReadCurrentAsync(orgId, bookingId, cancellationToken);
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
                    changed = await CreateAsync(orgId, stay, supplierOrgId, userId, cancellationToken);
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
            ? await StateAsync(current!.ServiceRequestId, current.Status, current.SupplierOrgId, cancellationToken)
            : await StateAsync(changed.Id, changed.Status, changed.SupplierOrgId, cancellationToken);
        return new BookingCleaningAssignment(outcome, state);
    }

    private async Task<ServiceRequest> CreateAsync(
        Guid orgId, CleaningAutomationService.StayFacts stay, Guid supplierOrgId, string userId, CancellationToken cancellationToken)
    {
        var setup = await ActiveSetupAsync(orgId, stay.PropertyId, cancellationToken);
        var start = await CleaningAutomationService.StartForAsync(db, orgId, stay, setup, cancellationToken);

        // The agreed price of the setup is the one of its supplier: another supplier answers with its own.
        var agreed = setup is { SupplierOrgId: { } setupSupplier, PriceCents: { } price } && setupSupplier == supplierOrgId ? price : (int?)null;
        var notes = agreed is null
            ? null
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
                AgreedAmountCents: agreed),
            cancellationToken);
    }

    private async Task<CleaningAutomationService.StayFacts> ReadStayOrThrowAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken) =>
        await CleaningAutomationService.ReadStayAsync(db, orgId, bookingId, cancellationToken)
        ?? throw new NotFoundException($"Booking {bookingId} not found for the cleaning")
        {
            Code = BookingCleaningAssignRules.BookingNotFound,
            MessageKey = BookingCleaningAssignRules.BookingNotFoundMessageKey,
        };

    private Task<PropertyCleaningSetup?> ActiveSetupAsync(Guid orgId, Guid propertyId, CancellationToken cancellationToken) =>
        db.PropertyCleaningSetups
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OrgId == orgId && s.PropertyId == propertyId && s.Active, cancellationToken);

    private async Task<BookingCleaningCurrent?> ReadCurrentAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken)
    {
        var requests = await db.ServiceRequests
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .OnlyVisibleToHost()
            .Where(r => r.OrgId == orgId
                        && r.RentalContext == ServiceRequestRentalContext.ShortRent
                        && r.Category == ServiceCategories.Cleaning
                        && r.BookingId == bookingId)
            .Select(r => new BookingCleaningCurrent(r.Id, r.SupplierOrgId, r.Status, r.CreatedAt))
            .ToListAsync(cancellationToken);
        return BookingCleaningAssignRules.CurrentOf(requests);
    }

    private async Task<BookingCleaningState> StateAsync(
        Guid serviceRequestId, ServiceRequestStatus status, Guid supplierOrgId, CancellationToken cancellationToken)
    {
        var name = await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => sp.OrgId == supplierOrgId)
            .Select(sp => sp.LegalName)
            .FirstOrDefaultAsync(cancellationToken);
        return new BookingCleaningState(serviceRequestId, status, supplierOrgId, name);
    }
}
