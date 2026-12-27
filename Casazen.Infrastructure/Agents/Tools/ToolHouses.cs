using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Properties.Services;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>The houses for short stays a tool speaks of when its service does not look at who asks: always among those the person and the flow reach.</summary>
internal static class ToolHouses
{
    public const int Most = 10;

    /// <summary>The houses named, all of them or none; with no name, the first active and not archived ones in the order of their names, and how many there are.</summary>
    public static async Task<(IReadOnlyList<Property> Houses, int Total)> OfAsync(
        AppDbContext db, IPropertyService properties, HouseScope reach, IReadOnlyList<Guid>? asked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentNullException.ThrowIfNull(reach);

        if (asked is { Count: > 0 })
        {
            var named = await NamedAsync(db, reach, asked, ct);
            return (named, named.Count);
        }

        var all = (await properties.GetPropertiesAsync(reach.Host, RentalMode.Short))
            .Where(property => property is { IsActive: true, ArchivedAt: null } && reach.Contains(property.Id))
            .OrderBy(property => property.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(property => property.Id)
            .ToList();
        return ([.. all.Take(Most)], all.Count);
    }

    // A house the flow may not work on is one that does not exist, as one outside the reach of the person is.
    public static Task<List<Property>> NamedAsync(AppDbContext db, HouseScope reach, IReadOnlyList<Guid> asked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reach);
        ArgumentNullException.ThrowIfNull(asked);
        return asked.All(id => reach.Contains(id)) ? ShortRentHouses.NamedAsync(db, reach.Host, asked, Most, ct) : throw ShortRentHouses.NotFound();
    }
}
