using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Suppliers.Contracts;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Suppliers.Services;

public sealed class SupplierWeekAvailabilityService(
    AppDbContext db,
    ISupplierAgendaService agenda,
    TimeProvider timeProvider) : ISupplierWeekAvailabilityService
{
    public async Task<SupplierWeekAvailability> FindAsync(
        IReadOnlyCollection<Guid> supplierOrgIds,
        string? category,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(supplierOrgIds);

        var (from, to) = SupplierWeek.StartingOn(timeProvider.TodayInRomeAsDateOnly());
        var services = await SupplierServiceCatalogService.PublicListingsOfMany(db, supplierOrgIds.Distinct().ToList())
            .AsNoTracking()
            .Where(l => l.DurationMinutes > 0 && (category == null || l.Category == category))
            .Select(l => new { l.OrgId, Duration = l.DurationMinutes!.Value, l.MinNoticeHours, l.WeekdaysMask })
            .Distinct()
            .ToListAsync(cancellationToken);

        var available = new List<Guid>();
        foreach (var supplier in services.GroupBy(s => s.OrgId).OrderBy(g => g.Key))
        {
            var input = await agenda.BuildPlanningInputAsync(supplier.Key, from, to, cancellationToken);
            if (supplier.Any(s => SupplierSlotPlanner
                    .PlanRange(from, to, input, new SupplierSlotQuery(s.Duration, s.MinNoticeHours, s.WeekdaysMask))
                    .Any(day => day.Slots.Count > 0)))
                available.Add(supplier.Key);
        }

        return new SupplierWeekAvailability(from, to, available);
    }
}
