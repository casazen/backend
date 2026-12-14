namespace Casazen.Core.Entities.Enums;

/// <summary>
/// The kind of accommodation a short-stay property is (SR-07a, the first step of «Aggiungi immobile»): the five choices of the
/// wizard. Stored as an integer in <c>Properties.AccommodationType</c>, <b>null = the host never said</b> (every property that
/// existed before the column): <b>append only</b>, never renumber or reuse a value.
/// </summary>
public enum AccommodationType
{
    Apartment = 0,

    HouseOrVilla = 1,

    TrulloOrMasseria = 2,

    LoftOrPenthouse = 3,

    RoomOrSuite = 4,
}

public enum BedType
{
    Single = 0,

    Double = 1,

    Queen = 2,

    King = 3,

    SofaBed = 4,

    Bunk = 5,

    Crib = 6,
}

public enum CompassPoint
{
    N = 0,
    NE = 1,
    E = 2,
    SE = 3,
    S = 4,
    SW = 5,
    W = 6,
    NW = 7,
}

/// <summary>
/// The kind of place a house stands in (DB-11a), what the schematic local map of the property page draws around it. Stored as an
/// integer in <c>Properties.AreaKind</c>, <b>null = the host never said</b>: <b>append only</b>, never renumber or reuse a value.
/// It also gives the house a label of the site (<c>campagna</c>, <c>mare</c>, <c>centro</c>): see <c>SiteProfileTags</c>.
/// </summary>
public enum PropertyAreaKind
{
    Country = 0,

    Coast = 1,

    Historic = 2,
}

public enum PropertyRoomType
{
    Bedroom = 0,

    LivingRoom = 1,

    Studio = 2,

    Other = 3,
}
