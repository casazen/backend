namespace Casazen.Core.Entities.Enums;

/// <summary>
/// What the house rules say about children (NF-37, AC-NF37-1): one of the three answers, next to pets, smoking, parties and the quiet hours.
/// Stored as an integer in <c>Properties.ChildrenPolicy</c>, <b>null = the host never said</b>: <b>append only</b>. It is the rule the
/// channel manager receives in its structured rules; the public page keeps reading <c>Properties.ChildrenWelcome</c> of the site profile.
/// </summary>
public enum ChildrenPolicy
{
    No = 0,

    OnRequest = 1,

    Yes = 2,
}

public enum PartiesPolicy
{
    No = 0,

    OnRequest = 1,
}

/// <summary>
/// What the house rules say about pets (SR-07a): one of the three answers of the wizard. Stored as an integer in
/// <c>Properties.PetsPolicy</c>, <b>null = the host never said</b>: <b>append only</b>. <see cref="Yes"/> keeps the amenity
/// <see cref="Casazen.Core.Enums.PropertyAmenity.PetFriendly"/> in the list of the property (and any other answer keeps it out):
/// see <see cref="Casazen.Core.Services.PropertyHouseRules.SyncAmenities"/>.
/// </summary>
public enum PetsPolicy
{
    No = 0,

    OnRequest = 1,

    Yes = 2,
}

/// <summary>
/// What the house rules say about smoking (SR-07a): one of the three answers of the wizard. Stored as an integer in
/// <c>Properties.SmokingPolicy</c>, <b>null = the host never said</b>: <b>append only</b>. <see cref="Yes"/> keeps the amenity
/// <see cref="Casazen.Core.Enums.PropertyAmenity.SmokingAllowed"/> in the list of the property (and any other answer keeps it
/// out): see <see cref="Casazen.Core.Services.PropertyHouseRules.SyncAmenities"/>.
/// </summary>
public enum SmokingPolicy
{
    No = 0,

    OutdoorsOnly = 1,

    Yes = 2,
}
