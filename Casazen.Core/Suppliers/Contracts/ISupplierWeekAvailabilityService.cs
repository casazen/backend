using Casazen.Core.Suppliers;

namespace Casazen.Core.Suppliers.Contracts;

public interface ISupplierWeekAvailabilityService
{
    /// <summary>
    /// Which of <paramref name="supplierOrgIds"/> have at least one free slot in the days of <see cref="SupplierWeek"/>, for a service they
    /// publish with a duration. A supplier that publishes none is left out: its calendar says nothing a host can count on.
    /// </summary>
    Task<SupplierWeekAvailability> FindAsync(
        IReadOnlyCollection<Guid> supplierOrgIds,
        string? category,
        CancellationToken cancellationToken = default);
}
