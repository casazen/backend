namespace Casazen.Core.Suppliers;

public sealed record SupplierWeekAvailability(DateOnly From, DateOnly To, IReadOnlyList<Guid> SupplierOrgIds);

public static class SupplierWeek
{
    public const int Days = 7;

    public static (DateOnly From, DateOnly To) StartingOn(DateOnly today) => (today, today.AddDays(Days - 1));
}
