using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Owners.Services;

// The caller of the owner portal has no org: each org it reaches is read in a scope of its own, as that org, and only for the owners and properties its
// grants name (ADR-011). No guest data leaves this service.
public sealed class OwnerPortalBookingService(IServiceScopeFactory scopes, TimeProvider clock) : IOwnerPortalBookingService
{
    public async Task<OwnerPortalBookingPage> ListAsync(
        OwnerPortalAccess access, DateOnly? from, DateOnly? to, OwnerPortalCountBy countBy, Guid? propertyId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        access.Require(OwnerPortalPermission.AccountingRead);
        if (propertyId is { } only)
            access.RequireOn(only, OwnerPortalPermission.AccountingRead);
        var (start, end) = PeriodOf(from, to);

        var rows = new List<OwnerPortalBookingRow>();
        foreach (var reach in Reach(access, propertyId))
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(reach.OrgId);
            var net = scope.ServiceProvider.GetRequiredService<IOwnerBookingNetService>();
            rows.AddRange(await net.ListForOwnerAsync(reach.OrgId, reach.OwnerId, reach.PropertyIds, start, end, countBy, ct));
        }

        var currencies = rows
            .GroupBy(r => r.Currency, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var list = g.OrderBy(r => r.Departure).ThenBy(r => r.BookingRef, StringComparer.Ordinal).ToList();
                return new OwnerPortalCurrencyGroup(g.Key, list, new OwnerPortalBookingTotals(
                    list.Sum(r => r.Stay), list.Sum(r => r.ChannelCommission), list.Sum(r => r.AgencyCommission), list.Sum(r => r.Costs),
                    list.Sum(r => r.Net), list.Sum(r => countBy == OwnerPortalCountBy.Nights ? r.NightsInPeriod : r.Nights)));
            })
            .ToList();
        return new OwnerPortalBookingPage(start, end, countBy, currencies);
    }

    public async Task<OwnerNetShare> GetNetAsync(OwnerPortalAccess access, string bookingRef, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        access.Require(OwnerPortalPermission.AccountingRead);
        foreach (var reach in Reach(access, null))
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(reach.OrgId);
            var net = scope.ServiceProvider.GetRequiredService<IOwnerBookingNetService>();
            if (await net.GetForOwnerAsync(reach.OrgId, reach.OwnerId, reach.PropertyIds, bookingRef, ct) is { } share)
                return share;
        }

        throw new NotFoundException("Booking not found")
        {
            Code = OwnerPortalBookingErrors.BookingNotFound,
            MessageKey = OwnerPortalBookingErrors.BookingNotFoundMessageKey,
        };
    }

    private (DateOnly From, DateOnly To) PeriodOf(DateOnly? from, DateOnly? to)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var start = from ?? new DateOnly(today.Year, today.Month, 1);
        var end = to ?? start.AddMonths(1).AddDays(-1);
        if (end < start || end.DayNumber - start.DayNumber + 1 > OwnerPortalBookingErrors.MaxDays)
            throw new DomainRuleException(OwnerPortalBookingErrors.PeriodInvalid, OwnerPortalBookingErrors.PeriodInvalidMessageKey, OwnerPortalBookingErrors.MaxDays);
        return (start, end);
    }

    private sealed record OwnerReach(Guid OrgId, Guid OwnerId, IReadOnlyCollection<Guid> PropertyIds);

    private static IEnumerable<OwnerReach> Reach(OwnerPortalAccess access, Guid? propertyId) =>
        access.With(OwnerPortalPermission.AccountingRead)
            .Where(g => propertyId is null || g.PropertyId == propertyId)
            .GroupBy(g => (g.OrgId, g.PropertyOwnerId))
            .Select(g => new OwnerReach(g.Key.OrgId, g.Key.PropertyOwnerId, g.Select(x => x.PropertyId).Distinct().ToList()));
}
