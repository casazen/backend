using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Casazen.Infrastructure.Regulatory.Services;

internal static class SwissNotificationQueries
{
    internal sealed record StayRead(TicinoStayFacts Facts, DateTime? ArrivedAt);

    internal static Task<List<StayRead>> ReadStaysAsync(AppDbContext context, Property property, DateOnly day, CancellationToken cancellationToken)
    {
        var from = StoredDay(day);
        var to = StoredDay(day.AddDays(1));
        return ReadStaysAsync(context, property, b => b.CheckInDate >= from && b.CheckInDate < to, cancellationToken);
    }

    internal static async Task<List<StayRead>> ReadStaysAsync(AppDbContext context, Property property, Expression<Func<Booking, bool>> which, CancellationToken cancellationToken)
    {
        var bookings = await context.Bookings
            .AsNoTracking()
            .Include(b => b.Guest)
            .Where(b => b.OrgId == property.OrgId
                && b.PropertyId == property.Id
                && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status)
                && b.NoShowAt == null)
            .Where(which)
            .OrderBy(b => b.CheckInDate)
            .ThenBy(b => b.Id)
            .ToListAsync(cancellationToken);
        if (bookings.Count == 0)
            return [];

        var ids = bookings.Select(b => b.Id).ToList();
        var guests = (await context.StayGuests
                .AsNoTracking()
                .Include(g => g.Guest)
                .Where(g => g.OrgId == property.OrgId && ids.Contains(g.BookingId))
                .ToListAsync(cancellationToken))
            .ToLookup(g => g.BookingId);

        return bookings.Select(b => new StayRead(TicinoStayFacts.From(b, guests[b.Id]), b.ArrivedAt)).ToList();
    }

    internal static async Task<string?> DisplayNameAsync(AppDbContext context, string userId, CancellationToken cancellationToken)
    {
        var user = await context.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.FirstName, u.LastName })
            .FirstOrDefaultAsync(cancellationToken);
        var name = user is null ? string.Empty : $"{user.FirstName} {user.LastName}".Trim();
        return name.Length == 0 ? null : name;
    }

    internal static bool IsUniqueViolation(Exception exception, string indexName)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres
                && postgres.ConstraintName == indexName)
                return true;
        }

        return false;
    }

    internal static DateTime StoredDay(DateOnly day) => DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
}
