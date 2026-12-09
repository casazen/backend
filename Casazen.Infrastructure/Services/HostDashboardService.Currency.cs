using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class HostDashboardService
{
    private sealed record MoneyScope(string Currency, IReadOnlyList<string> Currencies, IReadOnlySet<Guid> OtherCurrencyProperties)
    {
        public bool Covers(Guid propertyId) => !OtherCurrencyProperties.Contains(propertyId);
    }

    // The currency is chosen among the short-rent properties of the scope, the ones the Home and the reports are about; a deleted
    // property still has its stays, so it is left out by its own currency too and its money is never added to another currency's.
    private async Task<MoneyScope> MoneyScopeAsync(
        HostScope scope,
        Guid? propertyId,
        IReadOnlyCollection<Guid>? onlyThese,
        string? requested,
        CancellationToken cancellationToken)
    {
        var properties = db.Properties
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == scope.OrgId)
            .InScope(scope);
        if (propertyId is { } id)
            properties = properties.Where(p => p.Id == id);
        if (onlyThese is not null)
        {
            var ids = onlyThese.ToList();
            properties = properties.Where(p => ids.Contains(p.Id));
        }

        var rows = await properties
            .Select(p => new { p.Id, p.Currency, p.IsDeleted, p.RentalMode })
            .ToListAsync(cancellationToken);
        var choice = ReportCurrencyRules.Choose(
            rows.Where(p => !p.IsDeleted && p.RentalMode == RentalMode.Short).Select(p => p.Currency),
            requested);
        var others = rows
            .Where(p => StayCurrency.Normalize(p.Currency) != choice.Currency)
            .Select(p => p.Id)
            .ToHashSet();
        return new MoneyScope(choice.Currency, choice.Currencies, others);
    }

    private static IQueryable<Booking> InCurrency(IQueryable<Booking> bookings, MoneyScope money)
    {
        if (money.OtherCurrencyProperties.Count == 0)
            return bookings;

        var others = money.OtherCurrencyProperties.ToList();
        return bookings.Where(b => !others.Contains(b.PropertyId));
    }

    private static IQueryable<Payment> InCurrency(IQueryable<Payment> payments, MoneyScope money)
    {
        if (money.OtherCurrencyProperties.Count == 0)
            return payments;

        var others = money.OtherCurrencyProperties.ToList();
        return payments.Where(p => !others.Contains(p.Booking.PropertyId));
    }
}
