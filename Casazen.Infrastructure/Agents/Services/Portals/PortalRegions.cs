using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;

namespace Casazen.Infrastructure.Agents.Services.Portals;

internal static class PortalRegions
{
    /// <summary>The cards name a region with its ISTAT number («03»), a house with the letters of CasaZen («LOM»).</summary>
    public static IQueryable<Property> InRegionsOf(this IQueryable<Property> houses, PortalCard card)
    {
        if (card.Regions.Count == 0)
            return houses;

        var codes = card.Regions.Select(region => ItalianRegions.FindByIstatCode(region)?.Code).OfType<string>().ToList();
        return houses.Where(house => house.RegionCode != null && codes.Contains(house.RegionCode));
    }
}
