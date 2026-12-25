using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Portals;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>The next day something is due on a site: by then the access is needed.</summary>
internal static class PortalDue
{
    public static DateTime? Next(PortalCard card, PortalConnection connection, DateOnly today)
    {
        var days = card.Operations
            .Where(operation => operation.DueDay is not null && connection.AllowedOperations.Contains(operation.Key, StringComparer.Ordinal))
            .Select(operation =>
            {
                var last = PortalPeriod.Last(operation.Period, today);
                var due = last.Due(operation.DueDay!.Value);
                return due >= today ? due : last.Next().Due(operation.DueDay.Value);
            })
            .ToList();
        return days.Count == 0 ? null : days.Min().ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
    }
}
