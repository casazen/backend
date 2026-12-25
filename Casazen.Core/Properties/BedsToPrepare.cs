using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Properties;

/// <summary>Which beds of a house to make for the guests who arrive: the real beds first, the sofa beds only when somebody is left without one, the cot when children come.</summary>
public static class BedsToPrepare
{
    private static readonly BedType[] Order = [BedType.King, BedType.Queen, BedType.Double, BedType.Single, BedType.Bunk, BedType.SofaBed];

    /// <summary><c>null</c> when the house says nothing about its beds.</summary>
    public static IReadOnlyList<RoomBed>? For(IEnumerable<RoomBed> beds, int guests, int children)
    {
        ArgumentNullException.ThrowIfNull(beds);

        var known = beds.GroupBy(bed => bed.Type).ToDictionary(group => group.Key, group => group.Sum(bed => bed.Count));
        if (known.Count == 0)
            return null;

        var plan = new List<RoomBed>();
        var left = guests;
        foreach (var type in Order)
        {
            if (left <= 0 || !known.TryGetValue(type, out var available))
                continue;

            var places = type == BedType.Single ? 1 : 2;
            var used = Math.Min(available, (left + places - 1) / places);
            plan.Add(new RoomBed(type, used));
            left -= used * places;
        }

        if (children > 0 && known.ContainsKey(BedType.Crib))
            plan.Add(new RoomBed(BedType.Crib, 1));
        return plan;
    }
}
