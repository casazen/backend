namespace Casazen.Core.Entities.Enums;

/// <summary>
/// How the pet supplement of a property is charged (<c>Properties.PetFeeUnit</c>): once for the stay, or for every night of it.
/// Stored as an integer, <b>append only</b>; null on a property means <see cref="PerStay"/>.
/// </summary>
public enum PetFeeUnit
{
    PerStay = 0,

    PerNight = 1,
}
