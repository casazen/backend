using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Web.DTOs.Crm;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CrmProfileApiProofTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly CrmProfileFilter NoFilter = new();

    /// <summary>
    /// Permission rule: a collaborator limited to some properties never sees the guest of another property. One person stayed at the house the
    /// collaborator was given and, with another guest record, at one it was not: the profile is shown, with the stays, the spend and the channel of
    /// the first house only (not the totals stored on the profile, which are the whole org's), the name of the record it reaches and none of the
    /// other, in the list, in the search, in the detail and in the link to the guest record. The guest of the other house only, a welcome lead linked to no
    /// house and a guest of another org are not there; a collaborator with no property gets nothing, and the whole org sees what it should.
    /// </summary>
    [Fact]
    public async Task CrmProfiles_ScopedCaller_SeesOnlyProfilesOfItsProperties_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        var otherOrgId = Guid.NewGuid();
        Guid sharedId, rivalId, leadId, atGrantedId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var granted = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var hidden = CrmProfileApiWorld.AddHouse(seed, orgId, "Casa Bianca");
            seed.PropertyMemberAccesses.Add(new PropertyMemberAccess
            {
                OrgId = orgId,
                UserId = CrmProfileApiWorld.Collaborator,
                PropertyId = granted.Id,
            });

            var atGranted = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", "anna.rossi@example.com");
            var atHidden = CrmTestWorld.AddGuest(seed, orgId, "Annamaria", "Segreta", "anna.segreta@example.com");
            CrmTestWorld.AddBooking(seed, atGranted, granted.Id, BookingStatus.CheckedOut, BookingSource.Direct, -30, 2, 200m);
            CrmTestWorld.AddBooking(seed, atHidden, hidden.Id, BookingStatus.CheckedOut, BookingSource.Airbnb, -60, 3, 300m);
            var shared = CrmProfileApiWorld.NewProfile(orgId, atHidden.Id, stays: 2, spend: 500m);
            atGranted.GuestCrmProfileId = shared.Id;
            atHidden.GuestCrmProfileId = shared.Id;
            seed.GuestCrmProfiles.Add(shared);

            var rival = CrmProfileApiWorld.AddPerson(seed, orgId, "Bruno", "Verdi", hidden);
            var lead = CrmProfileApiWorld.NewProfile(orgId, null, stays: 0, spend: 0m);
            seed.GuestCrmProfiles.Add(lead);
            var leadContact = CrmProfileApiWorld.NewContact(
                orgId, lead.Id, GuestContactChannel.Email, "lea.gialli@example.com", GuestContactOrigin.WelcomePage, GuestContactLegalBasis.None);
            leadContact.DisplayName = "Lea Gialli";
            seed.GuestContacts.Add(leadContact);
            CrmProfileApiWorld.AddPerson(seed, otherOrgId, "Carla", "Neri");
            await seed.SaveChangesAsync(Ct);

            sharedId = shared.Id;
            rivalId = rival.Profile.Id;
            leadId = lead.Id;
            atGrantedId = atGranted.Id;
        }

        var restricted = new HostScope(orgId, GrantedToUserId: CrmProfileApiWorld.Collaborator);
        var orgWide = new HostScope(orgId);
        var noProperty = new HostScope(orgId, GrantedToUserId: "auth0|senza-strutture");
        await using var db = CrmTestWorld.Open(store);
        var service = CrmProfileApiWorld.ReadService(db, clock);

        var limited = await service.ListAsync(restricted, NoFilter, 1, 50, Ct);
        var item = Assert.Single(limited.Items);
        Assert.Equal(1, limited.TotalCount);
        Assert.Equal(sharedId, item.Id);
        Assert.Equal("Anna Rossi", item.DisplayName);
        Assert.Equal(1, item.TotalStays);
        Assert.Equal(200m, item.TotalSpend);
        Assert.Equal("Direct", Assert.Single(item.Channels));

        var whole = await service.ListAsync(orgWide, NoFilter, 1, 50, Ct);
        Assert.Equal(3, whole.TotalCount);
        Assert.True(whole.Items.Select(i => i.Id).ToHashSet().SetEquals([sharedId, rivalId, leadId]));
        var wholeShared = whole.Items.Single(i => i.Id == sharedId);
        Assert.Equal("Annamaria Segreta", wholeShared.DisplayName);
        Assert.Equal(2, wholeShared.TotalStays);
        Assert.Equal(500m, wholeShared.TotalSpend);
        var wholeLead = whole.Items.Single(i => i.Id == leadId);
        Assert.Equal("Lea Gialli", wholeLead.DisplayName);
        Assert.Equal("l***@example.com", wholeLead.EmailMasked);
        Assert.Equal(GuestContactLegalBasis.None, wholeLead.EmailBasis);

        var none = await service.ListAsync(noProperty, NoFilter, 1, 50, Ct);
        Assert.Empty(none.Items);
        Assert.Equal(0, none.TotalCount);

        Assert.Single((await service.ListAsync(restricted, new CrmProfileFilter(Search: "anna ross"), 1, 50, Ct)).Items);
        Assert.Empty((await service.ListAsync(restricted, new CrmProfileFilter(Search: "Segreta"), 1, 50, Ct)).Items);
        Assert.Empty((await service.ListAsync(restricted, new CrmProfileFilter(Search: "Bruno"), 1, 50, Ct)).Items);
        Assert.Single((await service.ListAsync(orgWide, new CrmProfileFilter(Search: "Segreta"), 1, 50, Ct)).Items);

        var detail = await service.GetAsync(restricted, sharedId, Ct);
        Assert.Equal("Trullo", Assert.Single(detail.Stays).PropertyName);
        Assert.Equal(1, detail.Totals.Stays);
        Assert.Equal(200m, detail.Totals.Spend);
        Assert.Equal("Trullo", Assert.Single(detail.Totals.ByProperty).PropertyName);
        Assert.Equal("Anna Rossi", detail.DisplayName);
        Assert.Equal(atGrantedId, detail.PrimaryGuestId);
        var rivalMissing = await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(restricted, rivalId, Ct));
        Assert.Equal("crm_profile_not_found", rivalMissing.Code);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(restricted, leadId, Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(noProperty, sharedId, Ct));
        Assert.Equal(2, (await service.GetAsync(orgWide, sharedId, Ct)).Stays.Count);
    }

    /// <summary>
    /// Permission rule (tenant isolation): a profile of another org is not there, for the list, the detail and the tags, whatever the reach of the
    /// caller in its own org. The tags of the other org's profile are not changed by the attempt; the same call in the right org works, and a list
    /// of tags that breaks the limits is refused (422) and changes nothing.
    /// </summary>
    [Fact]
    public async Task CrmProfiles_ProfileOfAnotherOrg_Is404_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgA = Guid.NewGuid();
        var orgB = Guid.NewGuid();
        Guid profileA, profileB;
        await using (var seed = CrmTestWorld.Open(store))
        {
            profileA = CrmProfileApiWorld.AddPerson(seed, orgA, "Anna", "Rossi").Profile.Id;
            profileB = CrmProfileApiWorld.AddPerson(seed, orgB, "Bruno", "Verdi").Profile.Id;
            await seed.SaveChangesAsync(Ct);
        }

        var scopeA = new HostScope(orgA);
        var scopeB = new HostScope(orgB);
        await using var db = CrmTestWorld.Open(store);
        var service = CrmProfileApiWorld.ReadService(db, clock);

        Assert.Equal(profileB, Assert.Single((await service.ListAsync(scopeB, NoFilter, 1, 50, Ct)).Items).Id);
        Assert.Equal(profileA, Assert.Single((await service.ListAsync(scopeA, NoFilter, 1, 50, Ct)).Items).Id);

        var detailMissing = await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(scopeB, profileA, Ct));
        Assert.Equal("crm_profile_not_found", detailMissing.Code);
        Assert.Equal("CrmProfileNotFound", detailMissing.MessageKey);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(scopeA, profileB, Ct));
        var tagsMissing = await Assert.ThrowsAsync<NotFoundException>(() => service.SetTagsAsync(scopeB, profileA, ["vip"], Ct));
        Assert.Equal("crm_profile_not_found", tagsMissing.Code);
        await Assert.ThrowsAsync<NotFoundException>(() => service.SetTagsAsync(scopeA, profileB, ["vip"], Ct));
        await using (var check = CrmTestWorld.Open(store))
        {
            Assert.All(await check.GuestCrmProfiles.AsNoTracking().ToListAsync(Ct), profile => Assert.Equal("[]", profile.TagsJson));
        }

        await service.SetTagsAsync(scopeA, profileA, ["vip", "famiglia"], Ct);
        Assert.Equal("vip,famiglia", string.Join(',', (await service.GetAsync(scopeA, profileA, Ct)).Tags));
        var duplicate = await Assert.ThrowsAsync<DomainRuleException>(() => service.SetTagsAsync(scopeA, profileA, ["Vip", "vip"], Ct));
        Assert.Equal("crm_tags_invalid", duplicate.Code);
        await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SetTagsAsync(scopeA, profileA, Enumerable.Range(0, CrmProfileRules.MaxTags + 1).Select(n => $"tag{n}").ToList(), Ct));
        await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SetTagsAsync(scopeA, profileA, [new string('x', CrmProfileRules.MaxTagLength + 1)], Ct));
        await Assert.ThrowsAsync<DomainRuleException>(() => service.SetTagsAsync(scopeA, profileA, null, Ct));
        Assert.Equal("vip,famiglia", string.Join(',', (await service.GetAsync(scopeA, profileA, Ct)).Tags));
    }

    /// <summary>
    /// Privacy rule: no DTO of the CRM carries a document, a birth date, a place of birth, a citizenship, a stay guest or an Alloggiati field.
    /// By shape (no property of any of these types is named after them) and by value: a guest whose record is full of them is listed and opened,
    /// and nothing of it is in the JSON the API would answer with.
    /// </summary>
    [Fact]
    public async Task CrmProfileDetail_NeverExposesAlloggiatiOrDocumentFields_Test()
    {
        var types = typeof(CrmProfileDetailDto).Assembly.GetTypes()
            .Where(type => type.Namespace == "Casazen.Web.DTOs.Crm")
            .Concat([
                typeof(CrmProfileListItem),
                typeof(CrmProfileDetail),
                typeof(CrmProfileStay),
                typeof(CrmProfileTotals),
                typeof(CrmContactView),
                typeof(CrmReviewSummary),
                typeof(CrmMergeCandidateView),
                typeof(CrmMergeProfileSummary),
                typeof(CrmMergeContactSummary),
            ])
            .ToList();
        Assert.True(types.Count >= 20, "The scan of the types of the profile API found almost nothing: it proves nothing.");
        var forbidden = new Regex("document|birth|place|nationality|citizenship|passport|stayguest|alloggiati", RegexOptions.IgnoreCase);
        var offending = types
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(property => $"{type.Name}.{property.Name}"))
            .Where(name => forbidden.IsMatch(name))
            .ToList();
        Assert.True(offending.Count == 0, "A document or registration field is in the CRM API: " + string.Join(", ", offending));

        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid profileId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var (profile, _, guest) = CrmProfileApiWorld.AddPerson(seed, orgId, "Greta", "Bianchi");
            guest.PhoneNumber = "+39 333 1112223";
            guest.DateOfBirth = new DateTime(1971, 3, 9, 0, 0, 0, DateTimeKind.Utc);
            guest.PlaceOfBirth = "Reykjavik";
            guest.Nationality = "Islandese";
            guest.DocumentType = GuestDocumentType.Passport;
            guest.DocumentNumber = "DOC-SEGRETO-4711";
            guest.DocumentIssuingCountry = "Atlantide";
            guest.Notes = "NOTA-PRIVATA";
            CrmProfileApiWorld.AddContact(
                seed, orgId, profile.Id, GuestContactChannel.Email, "greta.bianchi@example.com", GuestContactOrigin.DirectBooking, GuestContactLegalBasis.ServiceOnly, guestId: guest.Id);
            await seed.SaveChangesAsync(Ct);
            profileId = profile.Id;
        }

        await using var db = CrmTestWorld.Open(store);
        var service = CrmProfileApiWorld.ReadService(db, clock);
        var scope = new HostScope(orgId);
        var detail = CrmProfileDetailDto.From(await service.GetAsync(scope, profileId, Ct));
        var list = (await service.ListAsync(scope, NoFilter, 1, 50, Ct)).Items.Select(CrmProfileListItemDto.From).ToList();

        var json = JsonSerializer.Serialize(new { detail, list }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("Greta Bianchi", json, StringComparison.Ordinal);
        Assert.Contains("greta.bianchi@example.com", json, StringComparison.Ordinal);
        foreach (var secret in new[] { "DOC-SEGRETO-4711", "Reykjavik", "Islandese", "Atlantide", "NOTA-PRIVATA", "1971-03-09", "Passport", "333 1112223" })
            Assert.DoesNotContain(secret, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CrmProfiles_ContactsOfAnErasedGuest_AreNeitherShownNorFoundNorCounted_Test()
    {
        const string controlEmail = "carla.controllo@example.com";
        const string controlPhone = "+39 333 1112299";
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var index = CrmTestIndex.Create();
        var orgId = Guid.NewGuid();
        var erasedProfiles = new List<Guid>();
        var erasedContacts = new List<(string Email, string Phone)>();
        Guid controlId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var people = new[] { ("Elena", "Anonimizzata"), ("Dario", "Eliminato"), ("Alba", "Richiesta") };
            for (var n = 0; n < people.Length; n++)
            {
                var (first, last) = people[n];
                var (profile, _, guest) = CrmProfileApiWorld.AddPerson(seed, orgId, first, last);
                switch (n)
                {
                    case 0:
                        guest.DataAnonymizedDate = CrmTestWorld.Day(-3);
                        break;
                    case 1:
                        guest.IsDeleted = true;
                        break;
                    default:
                        guest.ErasureRequested = true;
                        break;
                }

                var email = $"{first}.{last}@example.com".ToLowerInvariant();
                var phone = $"+39 333 11122{n:00}";
                AddMarketableContacts(seed, index, orgId, profile, guest, email, phone);
                erasedProfiles.Add(profile.Id);
                erasedContacts.Add((email, phone));
            }

            var (control, _, controlGuest) = CrmProfileApiWorld.AddPerson(seed, orgId, "Carla", "Controllo");
            AddMarketableContacts(seed, index, orgId, control, controlGuest, controlEmail, controlPhone);
            await seed.SaveChangesAsync(Ct);
            controlId = control.Id;
        }

        var scope = new HostScope(orgId);
        await using var db = CrmTestWorld.Open(store);
        var service = CrmProfileApiWorld.ReadService(db, clock);

        var reachable = await service.ListAsync(scope, new CrmProfileFilter(ReachableByEmail: true), 1, 50, Ct);
        var listed = Assert.Single(reachable.Items);
        Assert.Equal(controlId, listed.Id);
        Assert.True(listed.EmailReachable);
        var unreachable = await service.ListAsync(scope, new CrmProfileFilter(ReachableByEmail: false), 1, 50, Ct);
        Assert.True(unreachable.Items.Select(item => item.Id).ToHashSet().SetEquals(erasedProfiles));
        Assert.All(unreachable.Items, item =>
        {
            Assert.False(item.EmailReachable);
            Assert.Equal(string.Empty, item.EmailMasked);
            Assert.Equal(string.Empty, item.DisplayName);
        });

        Assert.Equal(controlId, Assert.Single((await service.ListAsync(scope, new CrmProfileFilter(Search: controlEmail), 1, 50, Ct)).Items).Id);
        Assert.Equal(controlId, Assert.Single((await service.ListAsync(scope, new CrmProfileFilter(Search: controlPhone), 1, 50, Ct)).Items).Id);
        foreach (var (email, phone) in erasedContacts)
        {
            Assert.Empty((await service.ListAsync(scope, new CrmProfileFilter(Search: email), 1, 50, Ct)).Items);
            Assert.Empty((await service.ListAsync(scope, new CrmProfileFilter(Search: phone), 1, 50, Ct)).Items);
        }

        Assert.Empty((await service.ListAsync(scope, new CrmProfileFilter(Search: "Richiesta"), 1, 50, Ct)).Items);

        Assert.Equal(2, (await service.GetAsync(scope, controlId, Ct)).Contacts.Count);
        foreach (var profileId in erasedProfiles)
            Assert.Empty((await service.GetAsync(scope, profileId, Ct)).Contacts);
    }

    /// <summary>
    /// Permission rule: a profile groups the guest records of many stays, at many houses, so reaching one stay must not open what the person
    /// left at another house. A collaborator of the Trullo sees, on the profile of a guest who stayed at both houses, the address given at the
    /// Trullo stay and the one of the list imported for the Trullo; not the address given at the Casa Bianca stay, nor the one left at the
    /// welcome page of the Casa Bianca, nor a number entered by hand with no house. The search and the filter «reachable by e-mail» answer the
    /// same: a contact the collaborator does not see neither finds the profile nor makes it reachable. The whole org sees every contact.
    /// </summary>
    [Fact]
    public async Task CrmProfiles_ScopedCaller_SeesOnlyTheContactsGivenAtItsHouses_Test()
    {
        const string atTrullo = "anna.trullo@example.com";
        const string atBianca = "anna.bianca@example.com";
        const string welcomeAtBianca = "anna.benvenuto@example.com";
        const string listOfTrullo = "anna.lista@example.com";
        const string byHand = "+39 333 7654321";
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var index = CrmTestIndex.Create();
        var orgId = Guid.NewGuid();
        Guid sharedId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var granted = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var hidden = CrmProfileApiWorld.AddHouse(seed, orgId, "Casa Bianca");
            seed.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = orgId, UserId = CrmProfileApiWorld.Collaborator, PropertyId = granted.Id });
            var atGranted = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", atTrullo);
            var atHidden = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", atBianca);
            CrmTestWorld.AddBooking(seed, atGranted, granted.Id, BookingStatus.CheckedOut, BookingSource.Direct, -30, 2, 200m);
            CrmTestWorld.AddBooking(seed, atHidden, hidden.Id, BookingStatus.CheckedOut, BookingSource.Direct, -60, 3, 300m);
            var shared = CrmProfileApiWorld.NewProfile(orgId, atGranted.Id, stays: 2, spend: 500m);
            atGranted.GuestCrmProfileId = shared.Id;
            atHidden.GuestCrmProfileId = shared.Id;
            seed.GuestCrmProfiles.Add(shared);

            Hashed(index, CrmProfileApiWorld.AddContact(
                seed, orgId, shared.Id, GuestContactChannel.Email, atTrullo, GuestContactOrigin.DirectBooking, GuestContactLegalBasis.ServiceOnly, guestId: atGranted.Id));
            Hashed(index, CrmProfileApiWorld.AddContact(
                seed, orgId, shared.Id, GuestContactChannel.Email, atBianca, GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, guestId: atHidden.Id));
            Hashed(index, CrmProfileApiWorld.AddContact(
                seed, orgId, shared.Id, GuestContactChannel.Email, welcomeAtBianca, GuestContactOrigin.WelcomePage, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, propertyId: hidden.Id));
            Hashed(index, CrmProfileApiWorld.AddContact(
                seed, orgId, shared.Id, GuestContactChannel.Email, listOfTrullo, GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn, propertyId: granted.Id));
            Hashed(index, CrmProfileApiWorld.AddContact(
                seed, orgId, shared.Id, GuestContactChannel.Phone, byHand, GuestContactOrigin.Manual, GuestContactLegalBasis.ServiceOnly));
            await seed.SaveChangesAsync(Ct);
            sharedId = shared.Id;
        }

        var restricted = new HostScope(orgId, GrantedToUserId: CrmProfileApiWorld.Collaborator);
        var orgWide = new HostScope(orgId);
        await using var db = CrmTestWorld.Open(store);
        var service = CrmProfileApiWorld.ReadService(db, clock);

        var limited = await service.GetAsync(restricted, sharedId, Ct);
        Assert.True(limited.Contacts.Select(contact => contact.Value).ToHashSet().SetEquals([atTrullo, listOfTrullo]));
        Assert.Equal(5, (await service.GetAsync(orgWide, sharedId, Ct)).Contacts.Count);

        foreach (var hiddenValue in new[] { atBianca, welcomeAtBianca, byHand })
        {
            Assert.Empty((await service.ListAsync(restricted, new CrmProfileFilter(Search: hiddenValue), 1, 50, Ct)).Items);
            Assert.Equal(sharedId, Assert.Single((await service.ListAsync(orgWide, new CrmProfileFilter(Search: hiddenValue), 1, 50, Ct)).Items).Id);
        }

        Assert.Equal(sharedId, Assert.Single((await service.ListAsync(restricted, new CrmProfileFilter(Search: listOfTrullo), 1, 50, Ct)).Items).Id);
        Assert.Empty((await service.ListAsync(restricted, new CrmProfileFilter(ReachableByEmail: true), 1, 50, Ct)).Items);
        Assert.False(Assert.Single((await service.ListAsync(restricted, NoFilter, 1, 50, Ct)).Items).EmailReachable);
        Assert.True(Assert.Single((await service.ListAsync(orgWide, new CrmProfileFilter(ReachableByEmail: true), 1, 50, Ct)).Items).EmailReachable);
    }

    /// <summary>
    /// Privacy rule: an erased guest asked to be forgotten, so its stays open nothing. An address first given at the Casa Bianca and given again by
    /// a returning guest at the Trullo reaches the collaborator of the Trullo through that guest; once the returning guest is erased it does not,
    /// even if the link of the erased guest is still there. The same address given again by a guest who is not erased still reaches it.
    /// </summary>
    [Fact]
    public async Task CrmProfiles_ScopedCaller_SeesNoContactThroughAnErasedGuest_Test()
    {
        var store = CrmTestWorld.NewStore();
        var orgId = Guid.NewGuid();
        Guid throughErased, throughKept;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var granted = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var hidden = CrmProfileApiWorld.AddHouse(seed, orgId, "Casa Bianca");
            seed.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = orgId, UserId = CrmProfileApiWorld.Collaborator, PropertyId = granted.Id });

            Guid Returning(string name, bool erased)
            {
                var first = CrmTestWorld.AddGuest(seed, orgId, name, "Prima", $"{name}.prima@example.com");
                var again = CrmTestWorld.AddGuest(seed, orgId, name, "Ritorno", $"{name}.ritorno@example.com");
                CrmTestWorld.AddBooking(seed, first, hidden.Id, BookingStatus.CheckedOut, BookingSource.Direct, -90, 2, 200m);
                CrmTestWorld.AddBooking(seed, again, granted.Id, BookingStatus.CheckedOut, BookingSource.Direct, -30, 2, 200m);
                if (erased)
                    again.DataAnonymizedDate = CrmTestWorld.Day(-1);
                var profile = CrmProfileApiWorld.NewProfile(orgId, first.Id, stays: 2, spend: 400m);
                seed.GuestCrmProfiles.Add(profile);
                var contact = CrmProfileApiWorld.AddContact(
                    seed, orgId, profile.Id, GuestContactChannel.Email, $"{name}@example.com", GuestContactOrigin.DirectBooking, GuestContactLegalBasis.ServiceOnly, guestId: first.Id);
                seed.GuestContactSources.Add(new GuestContactSource { OrgId = orgId, GuestContactId = contact.Id, GuestId = again.Id, CreatedAt = contact.CreatedAt });
                return contact.Id;
            }

            throughErased = Returning("anna", erased: true);
            throughKept = Returning("bruno", erased: false);
            await seed.SaveChangesAsync(Ct);
        }

        await using var db = CrmTestWorld.Open(store);
        var service = CrmProfileApiWorld.ReadService(db, CrmTestWorld.Clock());
        var restricted = await service.ContactsInScope(new HostScope(orgId, GrantedToUserId: CrmProfileApiWorld.Collaborator)).Select(c => c.Id).ToListAsync(Ct);
        var orgWide = await service.ContactsInScope(new HostScope(orgId)).Select(c => c.Id).ToListAsync(Ct);

        Assert.Equal([throughKept], restricted);
        Assert.True(orgWide.ToHashSet().SetEquals([throughErased, throughKept]));
    }

    /// <summary>
    /// The list and the card say why an address cannot receive offers, so that the screen does not guess it from the basis alone: an imported
    /// line waits for the confirmation (the host may ask it), a past guest of a direct booking on soft opt-in is reachable with none (nobody asks
    /// it) with the soft opt-in of the stay, and waits for the confirmation like the imported line without it; a withdrawn address is withdrawn
    /// (nobody may ask it), a confirmed consent has no reason. The words travel to the screen unchanged.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CrmProfiles_ListAndCard_SayWhyAnAddressIsNotReachable_Test(bool checkInSoftOptIn)
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        var profiles = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using (var seed = CrmTestWorld.Open(store))
        {
            var house = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            void Person(string key, GuestContactOrigin origin, GuestContactLegalBasis basis, GuestContactConfirmation confirmation, bool suppressed)
            {
                var (profile, _, guest) = CrmProfileApiWorld.AddPerson(seed, orgId, "Ospite", key, house);
                CrmProfileApiWorld.AddContact(seed, orgId, profile.Id, GuestContactChannel.Email, $"{key}@example.com", origin, basis, confirmation, suppressed, guestId: guest.Id);
                profiles[key] = profile.Id;
            }

            Person("importato", GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, suppressed: false);
            Person("diretto", GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Unconfirmed, suppressed: false);
            Person("ritirato", GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, suppressed: true);
            Person("confermato", GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestContactConfirmation.Confirmed, suppressed: false);
            await seed.SaveChangesAsync(Ct);
        }

        var scope = new HostScope(orgId);
        await using var db = CrmTestWorld.Open(store);
        var service = CrmProfileApiWorld.ReadService(db, clock, checkInSoftOptIn ? new TestFeatureFlags(FeatureFlags.CheckInSoftOptIn) : null);
        var list = (await service.ListAsync(scope, NoFilter, 1, 50, Ct)).Items.Select(CrmProfileListItemDto.From).ToDictionary(item => item.Id);

        var expected = new[]
        {
            ("importato", (string?)CrmContactRules.ReasonNotConfirmed, false, true),
            checkInSoftOptIn ? ("diretto", null, true, false) : ("diretto", CrmContactRules.ReasonNotConfirmed, false, true),
            ("ritirato", CrmContactRules.ReasonSuppressed, false, false),
            ("confermato", null, true, false),
        };
        foreach (var (key, reason, reachable, canAsk) in expected)
        {
            var item = list[profiles[key]];
            Assert.Equal((reason, reachable), (item.EmailReachabilityReason, item.EmailReachable));
            var contact = CrmContactDto.From(Assert.Single((await service.GetAsync(scope, profiles[key], Ct)).Contacts));
            Assert.Equal((reason, canAsk), (contact.ReachabilityReason, contact.CanRequestConfirmation));
        }

        var json = JsonSerializer.Serialize(list[profiles["importato"]], new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"emailReachabilityReason\":\"not_confirmed\"", json, StringComparison.Ordinal);
    }

    private static void Hashed(ICrmContactIndex index, GuestContact contact) =>
        contact.ValueHash = index.Hash(contact.Channel == GuestContactChannel.Email
            ? CrmNormalizer.NormalizeEmail(contact.Value)
            : CrmNormalizer.NormalizePhone(contact.Value)!);

    private static void AddMarketableContacts(
        AppDbContext db,
        ICrmContactIndex index,
        Guid orgId,
        GuestCrmProfile profile,
        Guest guest,
        string email,
        string phone)
    {
        var address = CrmProfileApiWorld.NewContact(
            orgId, profile.Id, GuestContactChannel.Email, email, GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestContactConfirmation.Confirmed, guestId: guest.Id);
        address.ValueHash = index.Hash(CrmNormalizer.NormalizeEmail(email));
        var number = CrmProfileApiWorld.NewContact(
            orgId, profile.Id, GuestContactChannel.Phone, phone, GuestContactOrigin.Manual, GuestContactLegalBasis.ServiceOnly, guestId: guest.Id);
        number.ValueHash = index.Hash(CrmNormalizer.NormalizePhone(phone)!);
        db.GuestContacts.AddRange(address, number);
        CrmProfileApiWorld.AddSources(db, address);
        CrmProfileApiWorld.AddSources(db, number);
    }

    /// <summary>
    /// The conditions the list runs in SQL (the stays that happened, the e-mail contacts that may receive marketing) are written twice, once as
    /// a function and once over the columns: they must say the same for every combination, or the filter and the screen would disagree about who
    /// may be written to.
    /// </summary>
    [Fact]
    public void CrmRules_ConditionsRunInSql_AgreeWithTheRulesTheyTwin_Test()
    {
        var today = CrmTestWorld.Day(0);
        var stayOf = GuestMatchRules.StayOf(today).Compile();
        var upcomingOf = GuestMatchRules.UpcomingOf(today).Compile();
        foreach (var status in Enum.GetValues<BookingStatus>())
        {
            foreach (var offset in new[] { -3, -1, 0, 1, 3 })
            {
                foreach (DateTime? noShowAt in new DateTime?[] { null, today.AddDays(-4) })
                {
                    var booking = new Booking { Status = status, CheckOutDate = today.AddDays(offset), NoShowAt = noShowAt };
                    Assert.Equal(GuestMatchRules.IsStay(status, booking.CheckOutDate, noShowAt, today), stayOf(booking));
                    Assert.Equal(GuestMatchRules.IsUpcoming(status, booking.CheckOutDate, noShowAt, today), upcomingOf(booking));
                }
            }
        }

        var marketable = CrmReachability.StayTied.MarketableEmail.Compile();
        foreach (var origin in Enum.GetValues<GuestContactOrigin>())
        {
            foreach (var basis in Enum.GetValues<GuestContactLegalBasis>())
            {
                foreach (var confirmation in Enum.GetValues<GuestContactConfirmation>())
                {
                    foreach (var suppressed in new[] { false, true })
                    {
                        var contact = new GuestContact
                        {
                            Channel = GuestContactChannel.Email,
                            Origin = origin,
                            LegalBasis = basis,
                            Confirmation = confirmation,
                            IsSuppressed = suppressed,
                        };
                        Assert.Equal(CrmReachability.StayTied.CanReceiveMarketing(contact), marketable(contact));
                    }
                }
            }
        }
    }
}
