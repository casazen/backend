using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Properties.Services;

public static class ShortRentHouses
{
    /// <summary>
    /// The houses a caller names, in the order it named them, all of them or none: one of another organization, one outside the reach of the caller, one for long stays and an
    /// archived one are one that does not exist, so the answer never says which of them it is.
    /// </summary>
    public static async Task<List<Property>> NamedAsync(AppDbContext db, HostScope scope, IReadOnlyList<Guid> asked, int most, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(asked);

        var ids = asked.Distinct().ToList();
        if (ids.Count == 0 || ids.Count > most)
            throw new DomainRuleException(HostCalendarErrorCodes.TooManyProperties, HostCalendarErrorCodes.TooManyPropertiesMessageKey, most);

        var found = await db.Properties.AsNoTracking().Where(p => p.OrgId == scope.OrgId && p.ArchivedAt == null && ids.Contains(p.Id)).Where(PropertyRentalModeRules.IsShortRent).InScope(scope).ToListAsync(ct);
        return found.Count == ids.Count ? [.. ids.Select(id => found.First(property => property.Id == id))] : throw NotFound();
    }

    public static NotFoundException NotFound() => new("Property not found") { Code = ManualBlockErrorCodes.PropertyNotFound, MessageKey = ManualBlockErrorCodes.PropertyNotFoundMessageKey };
}
