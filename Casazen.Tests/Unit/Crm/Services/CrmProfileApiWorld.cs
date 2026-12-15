using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Casazen.Tests.Unit.Services;

internal static class CrmProfileApiWorld
{
    public const string Owner = "auth0|titolare";

    public const string Collaborator = "auth0|collaboratore";

    public static CrmProfileReadService ReadService(AppDbContext db, TimeProvider clock, IFeatureFlags? flags = null) =>
        new(db, CrmTestIndex.Create(), Options.Create(new CrmOptions()), clock, NullLogger<CrmProfileReadService>.Instance, flags);

    public static CrmProfileMergeService MergeService(AppDbContext db, TimeProvider clock) =>
        new(db, ReadService(db, clock), CrmTestWorld.Matching(db, clock), clock, NullLogger<CrmProfileMergeService>.Instance);

    public static GuestCrmProfile NewProfile(Guid orgId, Guid? primaryGuestId, int stays, decimal spend) => new()
    {
        OrgId = orgId,
        CompositeKeyHash = Guid.NewGuid().ToString("N"),
        Country = "Italia",
        Language = "it",
        TotalStays = stays,
        TotalSpend = spend,
        PropertyIdsJson = "[]",
        TagsJson = "[]",
        FirstStayAt = CrmTestWorld.Day(-60),
        LastStayAt = CrmTestWorld.Day(-30),
        PrimaryGuestId = primaryGuestId,
    };

    public static GuestContact NewContact(
        Guid orgId,
        Guid profileId,
        GuestContactChannel channel,
        string value,
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestContactConfirmation confirmation = GuestContactConfirmation.Unconfirmed,
        bool suppressed = false,
        Guid? guestId = null)
    {
        return new GuestContact
        {
            OrgId = orgId,
            GuestCrmProfileId = profileId,
            GuestId = guestId,
            Channel = channel,
            Value = value,
            ValueHash = Guid.NewGuid().ToString("N"),
            Origin = origin,
            LegalBasis = basis,
            Confirmation = confirmation,
            IsSuppressed = suppressed,
            CreatedAt = CrmTestWorld.Day(-40),
            UpdatedAt = CrmTestWorld.Day(-40),
        };
    }

    /// <summary>
    /// A contact as the writers record it: given by a guest (at the stays of that guest) or at a house (its welcome page, a list imported for it).
    /// A caller limited to some houses sees a contact only through such a source, so a test that leaves it out tests a contact no writer makes.
    /// </summary>
    public static GuestContact AddContact(
        AppDbContext db,
        Guid orgId,
        Guid profileId,
        GuestContactChannel channel,
        string value,
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestContactConfirmation confirmation = GuestContactConfirmation.Unconfirmed,
        bool suppressed = false,
        Guid? guestId = null,
        Guid? propertyId = null)
    {
        var contact = NewContact(orgId, profileId, channel, value, origin, basis, confirmation, suppressed, guestId);
        db.GuestContacts.Add(contact);
        AddSources(db, contact, propertyId);
        return contact;
    }

    public static void AddSources(AppDbContext db, GuestContact contact, Guid? propertyId = null)
    {
        if (contact.GuestId is { } guestId)
            db.GuestContactSources.Add(new GuestContactSource { OrgId = contact.OrgId, GuestContactId = contact.Id, GuestId = guestId, CreatedAt = contact.CreatedAt });
        if (propertyId is { } houseId)
            db.GuestContactSources.Add(new GuestContactSource { OrgId = contact.OrgId, GuestContactId = contact.Id, PropertyId = houseId, CreatedAt = contact.CreatedAt });
    }

    public static (GuestCrmProfile Profile, Property House, Guest Guest) AddPerson(
        AppDbContext db,
        Guid orgId,
        string firstName,
        string lastName,
        Property? house = null)
    {
        house ??= AddHouse(db, orgId, $"Casa {lastName}");
        var guest = CrmTestWorld.AddGuest(db, orgId, firstName, lastName, $"{firstName}.{lastName}@example.com".ToLowerInvariant());
        CrmTestWorld.AddBooking(db, guest, house.Id, BookingStatus.CheckedOut, BookingSource.Direct, -30, 2, 200m);
        var profile = NewProfile(orgId, guest.Id, stays: 1, spend: 200m);
        guest.GuestCrmProfileId = profile.Id;
        db.GuestCrmProfiles.Add(profile);
        return (profile, house, guest);
    }

    public static Property AddHouse(AppDbContext db, Guid orgId, string name)
    {
        var house = HostScopeScenario.NewProperty(orgId, Owner, name);
        db.Properties.Add(house);
        return house;
    }
}
