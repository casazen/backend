using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Cleaning.Services;

internal static class BookingCleaningReader
{
    private const int FreeStepMinutes = 15;

    public static async Task<CleaningAutomationService.StayFacts> StayAsync(
        AppDbContext db, Guid orgId, Guid bookingId, CancellationToken cancellationToken) =>
        await CleaningAutomationService.ReadStayAsync(db, orgId, bookingId, cancellationToken)
        ?? throw new NotFoundException($"Booking {bookingId} not found for the cleaning")
        {
            Code = BookingCleaningAssignRules.BookingNotFound,
            MessageKey = BookingCleaningAssignRules.BookingNotFoundMessageKey,
        };

    public static Task<PropertyCleaningSetup?> ActiveSetupAsync(
        AppDbContext db, Guid orgId, Guid propertyId, CancellationToken cancellationToken) =>
        db.PropertyCleaningSetups
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.OrgId == orgId && s.PropertyId == propertyId && s.Active, cancellationToken);

    public static IQueryable<ServiceRequest> Requests(AppDbContext db, Guid orgId, Guid bookingId) =>
        AllRequests(db, orgId, bookingId).OnlyVisibleToHost();

    public static async Task<List<ServiceRequest>> RequestsAtAsync(AppDbContext db, Guid orgId, Guid bookingId, DateTime moment, CancellationToken cancellationToken) =>
        [.. ServiceRequestPast.VisibleToHostAt(await AllRequests(db, orgId, bookingId).Include(r => r.Group).ToListAsync(cancellationToken), moment)];

    private static IQueryable<ServiceRequest> AllRequests(AppDbContext db, Guid orgId, Guid bookingId) =>
        db.ServiceRequests
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(r => r.OrgId == orgId
                        && r.RentalContext == ServiceRequestRentalContext.ShortRent
                        && r.Category == ServiceCategories.Cleaning
                        && r.BookingId == bookingId);

    public static async Task<BookingCleaningCurrent?> CurrentAsync(
        AppDbContext db, Guid orgId, Guid bookingId, CancellationToken cancellationToken)
    {
        var requests = await Requests(db, orgId, bookingId)
            .Select(r => new BookingCleaningCurrent(r.Id, r.SupplierOrgId, r.Status, r.CreatedAt))
            .ToListAsync(cancellationToken);
        return BookingCleaningAssignRules.CurrentOf(requests);
    }

    public static async Task<BookingCleaningState> StateAsync(
        AppDbContext db, Guid serviceRequestId, ServiceRequestStatus status, Guid supplierOrgId, CancellationToken cancellationToken)
    {
        var name = await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => sp.OrgId == supplierOrgId)
            .Select(sp => sp.LegalName)
            .FirstOrDefaultAsync(cancellationToken);
        return new BookingCleaningState(serviceRequestId, status, supplierOrgId, name);
    }

    public static DateTime ToUtc(DateTime local, TimeZoneInfo zone) =>
        RomeCalendar.ToUtc(DateOnly.FromDateTime(local), new TimeOnly(local.Hour, local.Minute), zone);

    public static DateTime FutureStart(DateTime local, TimeZoneInfo zone, TimeProvider timeProvider)
    {
        var start = ToUtc(local, zone);
        return start >= timeProvider.GetUtcNow().UtcDateTime
            ? start
            : throw new DomainRuleException(BookingCleaningScheduleRules.StartInPast, BookingCleaningScheduleRules.StartInPastMessageKey);
    }

    // The same check a request meets when it is sent, repeated over the rest of the day: the first start with room for the whole job.
    public static async Task<DateTime?> FreeFromAsync(
        ISupplierAgendaService agenda,
        Guid supplierOrgId,
        DateTime start,
        int durationMinutes,
        Guid? exceptRequestId,
        CancellationToken cancellationToken)
    {
        var day = RomeCalendar.DateInRome(start);
        var input = await agenda.BuildPlanningInputAsync(supplierOrgId, day, day.AddDays(1), exceptRequestId, cancellationToken);
        for (var at = start; RomeCalendar.DateInRome(at) == day; at = at.AddMinutes(FreeStepMinutes))
        {
            var end = at.AddMinutes(durationMinutes);
            if (RomeCalendar.DateInRome(end.AddTicks(-1)) == day && SupplierSlotPlanner.CanFit(input, at, end))
                return at;
        }

        return null;
    }
}
