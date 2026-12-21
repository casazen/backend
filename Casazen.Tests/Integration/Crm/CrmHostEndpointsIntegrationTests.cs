using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class CrmHostConsentFactory : ConsentCollectionFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Features:CrmMarketing"] = "true",
                ["Features:CheckInSoftOptIn"] = "true",
            }));
    }
}

/// <summary>
/// The permissions of the endpoints of the host, over the real pipeline on PostgreSQL (the roles and the contexts come from the migration
/// seed). <c>POST api/crm/contacts/{id}/send-confirmation</c>: a contact of another org is a 404, a collaborator
/// «Solo alcuni» reaches the contacts given at its properties and no other (a lead given at no house never), the owner reaches the
/// whole org, and each outcome of the service has its status and its code. <c>api/properties/{id}/welcome-link</c>: a property of another org is a
/// 404, a property the caller does not reach or may not edit is a 403, and nothing is written for a refused call.
/// </summary>
public class CrmHostEndpointsIntegrationTests(CrmHostConsentFactory factory) : IClassFixture<CrmHostConsentFactory>
{
    private sealed record Contact(Guid Id, string Address);

    private sealed record World(
        Guid OrgId,
        string OwnerId,
        string CollaboratorId,
        Guid CasaA,
        Guid CasaB,
        Guid CasaOfAnotherOrg,
        Contact Reachable,
        Contact Hidden,
        Contact Lead,
        Contact OfAnotherOrg);

    /// <summary>
    /// Permission rule (scope): the collaborator who was given Casa A reaches the contact given at Casa A and gets the same
    /// 404 as a contact that does not exist for the one of Casa B, for the address another guest of the same profile gave at Casa B, for a lead
    /// with no profile and for another org's; nothing is queued for those. The owner reaches the whole org (Casa B, the lead) and never another
    /// org's contact.
    /// </summary>
    [PostgresFact]
    public async Task SendConfirmation_CollaboratorOfSomeProperties_ReachesOnlyTheContactsOfItsProperties_Test()
    {
        var world = await NewWorldAsync();
        var profileA = await StayAsync(world.OrgId, world.CasaA, world.Reachable.Id);
        await StayAsync(world.OrgId, world.CasaB, world.Hidden.Id);
        var givenAtB = (await GuestWithStayAsync(world.OrgId, world.CasaB, profileA)).Contact;
        using var collaborator = factory.CreateAuthenticatedClient(world.CollaboratorId);
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");

        var own = await collaborator.PostAsync(SendConfirmation(world.Reachable.Id), null);

        Assert.Equal(HttpStatusCode.Accepted, own.StatusCode);
        Assert.True((await own.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sent").GetBoolean());
        foreach (var other in new[] { world.Hidden, givenAtB, world.Lead, world.OfAnotherOrg })
        {
            await OrgTeamHttp.AssertProblemAsync(
                await collaborator.PostAsync(SendConfirmation(other.Id), null), HttpStatusCode.NotFound, "crm_contact_not_found");
        }

        Assert.Equal(world.Reachable.Address, Assert.Single(factory.SentEmails(), mail => mail.To == world.Reachable.Address).To);
        Assert.DoesNotContain(
            factory.SentEmails(),
            mail => mail.To == world.Hidden.Address || mail.To == givenAtB.Address || mail.To == world.Lead.Address || mail.To == world.OfAnotherOrg.Address);

        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsync(SendConfirmation(world.Hidden.Id), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsync(SendConfirmation(givenAtB.Id), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsync(SendConfirmation(world.Lead.Id), null)).StatusCode);
        await OrgTeamHttp.AssertProblemAsync(
            await owner.PostAsync(SendConfirmation(world.OfAnotherOrg.Id), null), HttpStatusCode.NotFound, "crm_contact_not_found");
        Assert.DoesNotContain(factory.SentEmails(), mail => mail.To == world.OfAnotherOrg.Address);
    }

    /// <summary>
    /// The welcome page is anonymous: whoever holds the printed code of Casa A may type the address of a guest who stayed only at Casa B. The
    /// profile of that guest keeps its houses, so the collaborator of Casa A neither finds it nor asks its confirmation; the owner still does.
    /// </summary>
    [PostgresFact]
    public async Task SendConfirmation_AfterTheWelcomeFormOfItsHouseTypedAGuestOfAnotherHouse_IsStill404ForTheCollaborator_Test()
    {
        var world = await NewWorldAsync();
        var guestOfB = await GuestWithStayAsync(world.OrgId, world.CasaB);
        using var collaborator = factory.CreateAuthenticatedClient(world.CollaboratorId);
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");
        using var anonymous = factory.CreateClient();
        var token = await WelcomeTokenAsync(world.OrgId, world.CasaA);

        var posted = await anonymous.PostAsJsonAsync(
            $"/api/public/welcome/{token}/consent",
            new { email = guestOfB.Contact.Address, consentEmail = true, adultConfirmed = true, consentVersion = ConsentCollectionFactory.MarketingVersion, language = "it" });

        Assert.Equal(HttpStatusCode.Accepted, posted.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profile = await db.GuestCrmProfiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == guestOfB.ProfileId);
            Assert.DoesNotContain(world.CasaA.ToString(), profile.PropertyIdsJson, StringComparison.OrdinalIgnoreCase);
        }

        await OrgTeamHttp.AssertProblemAsync(
            await collaborator.PostAsync(SendConfirmation(guestOfB.Contact.Id), null), HttpStatusCode.NotFound, "crm_contact_not_found");
        Assert.Empty(ProfileIds(await SearchAsync(collaborator, new { search = guestOfB.Contact.Address })));
        Assert.Equal([guestOfB.ProfileId], ProfileIds(await SearchAsync(owner, new { search = guestOfB.Contact.Address })));
    }

    /// <summary>
    /// A list the host imported for Casa B is the host's data as much as a stay: typing one of its addresses in the welcome form of Casa A adds
    /// Casa A neither to the profile nor to the sources of the address, so the collaborator of Casa A still neither finds it nor asks its
    /// confirmation; the owner still does.
    /// </summary>
    [PostgresFact]
    public async Task SendConfirmation_AfterTheWelcomeFormOfItsHouseTypedAnAddressImportedForAnotherHouse_IsStill404ForTheCollaborator_Test()
    {
        var world = await NewWorldAsync();
        var (profileId, imported) = await ImportedAtAsync(world.OrgId, world.CasaB);
        using var collaborator = factory.CreateAuthenticatedClient(world.CollaboratorId);
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");
        using var anonymous = factory.CreateClient();
        var token = await WelcomeTokenAsync(world.OrgId, world.CasaA);

        var posted = await anonymous.PostAsJsonAsync(
            $"/api/public/welcome/{token}/consent",
            new { email = imported.Address, consentEmail = true, adultConfirmed = true, consentVersion = ConsentCollectionFactory.MarketingVersion, language = "it" });

        Assert.Equal(HttpStatusCode.Accepted, posted.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profile = await db.GuestCrmProfiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == profileId);
            Assert.DoesNotContain(world.CasaA.ToString(), profile.PropertyIdsJson, StringComparison.OrdinalIgnoreCase);
            Assert.False(await db.GuestContactSources.IgnoreQueryFilters().AnyAsync(source => source.GuestContactId == imported.Id && source.PropertyId == world.CasaA));
        }

        await OrgTeamHttp.AssertProblemAsync(
            await collaborator.PostAsync(SendConfirmation(imported.Id), null), HttpStatusCode.NotFound, "crm_contact_not_found");
        Assert.Empty(ProfileIds(await SearchAsync(collaborator, new { search = imported.Address })));
        Assert.Equal([profileId], ProfileIds(await SearchAsync(owner, new { search = imported.Address })));
    }

    /// <summary>
    /// An erased guest asked to be forgotten: the address it gave is hidden from every caller, the owner too, and no e-mail is queued for it.
    /// </summary>
    [PostgresFact]
    public async Task SendConfirmation_ContactOfAnErasedGuest_Is404EvenForTheOwner_Test()
    {
        var world = await NewWorldAsync();
        var erased = await GuestWithStayAsync(world.OrgId, world.CasaA, erasureRequested: true);
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");

        await OrgTeamHttp.AssertProblemAsync(
            await owner.PostAsync(SendConfirmation(erased.Contact.Id), null), HttpStatusCode.NotFound, "crm_contact_not_found");
        Assert.DoesNotContain(factory.SentEmails(), mail => mail.To == erased.Contact.Address);
    }

    /// <summary>
    /// Each answer of the confirmation has its own status and code. With the soft opt-in of the stay, an address the guest gave for the stay
    /// (here on the guest page of the booking) reaches the campaigns with no confirmation, so the host may not ask one: 422, like a channel with
    /// no double opt-in.
    /// </summary>
    [PostgresFact]
    public async Task SendConfirmation_EachOutcome_AnswersItsOwnStatusAndCode_Test()
    {
        var world = await NewWorldAsync();
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");
        var waiting = await SeedEmailContactAsync(world.OrgId);
        var whatsApp = await SeedWhatsAppContactAsync(world.OrgId);
        var givenForTheStay = await SeedEmailContactAsync(world.OrgId, givenForAStay: true);
        var atTheMaximum = await SeedEmailContactAsync(world.OrgId, sentCount: 3);
        var optedOut = await SeedEmailContactAsync(world.OrgId, optedOut: true);
        var refused = await SeedEmailContactAsync(world.OrgId);

        var first = await owner.PostAsync(SendConfirmation(waiting.Id), null);
        var second = await owner.PostAsync(SendConfirmation(waiting.Id), null);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.True((await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sent").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.False((await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sent").GetBoolean());
        Assert.Single(factory.SentEmails(), mail => mail.To == waiting.Address);

        await OrgTeamHttp.AssertProblemAsync(
            await owner.PostAsync(SendConfirmation(whatsApp.Id), null), HttpStatusCode.UnprocessableEntity, "crm_confirmation_not_required");
        await OrgTeamHttp.AssertProblemAsync(
            await owner.PostAsync(SendConfirmation(givenForTheStay.Id), null), HttpStatusCode.UnprocessableEntity, "crm_confirmation_not_required");
        Assert.DoesNotContain(factory.SentEmails(), mail => mail.To == givenForTheStay.Address);
        await OrgTeamHttp.AssertProblemAsync(
            await owner.PostAsync(SendConfirmation(atTheMaximum.Id), null), HttpStatusCode.Conflict, "crm_confirmation_limit_reached");
        await OrgTeamHttp.AssertProblemAsync(
            await owner.PostAsync(SendConfirmation(optedOut.Id), null), HttpStatusCode.Conflict, "crm_contact_suppressed");
        Assert.DoesNotContain(factory.SentEmails(), mail => mail.To == atTheMaximum.Address || mail.To == optedOut.Address);

        factory.RefuseEmails = true;
        try
        {
            await OrgTeamHttp.AssertProblemAsync(
                await owner.PostAsync(SendConfirmation(refused.Id), null),
                HttpStatusCode.ServiceUnavailable,
                "marketing_confirmation_unavailable");
        }
        finally
        {
            factory.RefuseEmails = false;
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await db.GuestContacts.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == refused.Id);
            Assert.Equal((0, GuestContactConfirmation.Unconfirmed), (stored.ConfirmationSentCount, stored.Confirmation));
            Assert.Null(stored.ConfirmationSentAt);
        }

        var again = await owner.PostAsync(SendConfirmation(refused.Id), null);

        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.True((await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sent").GetBoolean());
        Assert.Single(factory.SentEmails(), mail => mail.To == refused.Address);
    }

    [PostgresFact]
    public async Task WelcomeLink_HostEndpoints_AnswerByTheOrgTheReachAndThePermissionOfTheCaller_Test()
    {
        var world = await NewWorldAsync();
        var legacyId = await AddAccountWithoutTeamAsync(world.OrgId);
        var casaOfLegacy = await AddPropertyAsync(world.OrgId, legacyId, "Casa creata dall'account");
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");
        using var collaborator = factory.CreateAuthenticatedClient(world.CollaboratorId);
        using var legacy = factory.CreateAuthenticatedClient(legacyId);
        using var anonymous = factory.CreateClient();

        var none = await owner.GetFromJsonAsync<JsonElement>(WelcomeLink(world.CasaB));
        var created = await owner.PostAsync(WelcomeLink(world.CasaB), null);
        var again = await owner.PostAsync(WelcomeLink(world.CasaB), null);
        var rotated = await owner.PostAsync(WelcomeLink(world.CasaB, "/rotate"), null);

        Assert.False(none.GetProperty("active").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var firstUrl = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();
        Assert.Contains("/benvenuto/", firstUrl, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(firstUrl, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString());
        Assert.Equal(HttpStatusCode.Created, rotated.StatusCode);
        var secondUrl = (await rotated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();
        Assert.NotEqual(firstUrl, secondUrl);

        await OrgTeamHttp.AssertProblemAsync(
            await owner.GetAsync(WelcomeLink(world.CasaOfAnotherOrg)), HttpStatusCode.NotFound, "property_not_found");
        await OrgTeamHttp.AssertProblemAsync(
            await owner.PostAsync(WelcomeLink(world.CasaOfAnotherOrg), null), HttpStatusCode.NotFound, "property_not_found");
        await OrgTeamHttp.AssertProblemAsync(
            await owner.PostAsync(WelcomeLink(world.CasaOfAnotherOrg, "/rotate"), null), HttpStatusCode.NotFound, "property_not_found");

        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.PostAsync(WelcomeLink(world.CasaA), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await legacy.PostAsync(WelcomeLink(casaOfLegacy), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await legacy.GetAsync(WelcomeLink(world.CasaB))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await legacy.PostAsync(WelcomeLink(world.CasaB), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await legacy.PostAsync(WelcomeLink(world.CasaB, "/rotate"), null)).StatusCode);

        var kept = await owner.GetFromJsonAsync<JsonElement>(WelcomeLink(world.CasaB));
        Assert.Equal(secondUrl, kept.GetProperty("url").GetString());
        Assert.False((await owner.GetFromJsonAsync<JsonElement>(WelcomeLink(world.CasaA))).GetProperty("active").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(WelcomeLink(world.CasaB))).StatusCode);
    }

    [PostgresFact]
    public async Task SearchGuests_TheFiltersInTheBody_AnswerTheListOfTheCallerScope_Test()
    {
        var world = await NewWorldAsync();
        var profileA = await StayAsync(world.OrgId, world.CasaA, world.Reachable.Id);
        var profileB = await StayAsync(world.OrgId, world.CasaB, world.Hidden.Id);
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");
        using var collaborator = factory.CreateAuthenticatedClient(world.CollaboratorId);

        var byEmail = await SearchAsync(owner, new { search = world.Reachable.Address.ToUpperInvariant() });
        var sameByGet = await owner.GetFromJsonAsync<JsonElement>($"/api/crm/guests?search={Uri.EscapeDataString(world.Reachable.Address)}");
        var otherOrg = await SearchAsync(owner, new { search = world.OfAnotherOrg.Address });
        var collaboratorOwn = await SearchAsync(collaborator, new { search = world.Reachable.Address });
        var collaboratorOther = await SearchAsync(collaborator, new { search = world.Hidden.Address });
        var collaboratorAll = await SearchAsync(collaborator, new { sort = "spend", page = 1, pageSize = 50 });
        var tooLong = await SearchAsync(owner, new { search = new string('a', 150), sort = "name" });

        Assert.Equal([profileA], ProfileIds(byEmail));
        Assert.Equal(ProfileIds(sameByGet), ProfileIds(byEmail));
        Assert.Empty(ProfileIds(otherOrg));
        Assert.Equal([profileA], ProfileIds(collaboratorOwn));
        Assert.Empty(ProfileIds(collaboratorOther));
        Assert.Equal([profileA], ProfileIds(collaboratorAll));
        Assert.Equal(50, collaboratorAll.GetProperty("pageSize").GetInt32());
        Assert.Empty(ProfileIds(tooLong));
        Assert.DoesNotContain(profileB, ProfileIds(collaboratorAll));
    }

    [PostgresFact]
    public async Task GuestLists_ACollaboratorGivenNoProperty_GetAnEmptyListAndNeverTheWholeOrg_Test()
    {
        var world = await NewWorldAsync();
        var profileA = await StayAsync(world.OrgId, world.CasaA, world.Reachable.Id);
        var profileB = await StayAsync(world.OrgId, world.CasaB, world.Hidden.Id);
        var givenNothing = await AddCollaboratorGivenNoPropertyAsync(world.OrgId);
        using var collaborator = factory.CreateAuthenticatedClient(givenNothing);
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");

        Assert.Superset(new HashSet<Guid> { profileA, profileB }, ProfileIds(await SearchAsync(owner, new { })).ToHashSet());
        Assert.Empty(ProfileIds(await SearchAsync(collaborator, new { })));
        Assert.Empty(ProfileIds(await SearchAsync(collaborator, new { search = world.Reachable.Address })));
        Assert.Empty(ProfileIds(await collaborator.GetFromJsonAsync<JsonElement>("/api/crm/guests")));
        Assert.Equal(2, ProfileIds(await RegistryAsync(owner)).Count);
        Assert.Empty(ProfileIds(await RegistryAsync(collaborator)));
    }

    [PostgresFact]
    public async Task GuestLists_AMemberWithoutTheShortRentGuestPermission_GetTheGenericForbidden_Test()
    {
        var world = await NewWorldAsync();
        var longRentOnly = await OrgTeamHttp.AddMemberAsync(factory, world.OrgId, OrgRole.Collaborator, ["long-rent"]);
        using var member = factory.CreateAuthenticatedClient(longRentOnly);

        await OrgTeamHttp.AssertProblemAsync(
            await member.PostAsJsonAsync("/api/crm/guests/search", new { }), HttpStatusCode.Forbidden, "forbidden");
        await OrgTeamHttp.AssertProblemAsync(await member.GetAsync("/api/crm/guests"), HttpStatusCode.Forbidden, "forbidden");
        await OrgTeamHttp.AssertProblemAsync(
            await member.PostAsJsonAsync("/api/guests/search", new { }), HttpStatusCode.Forbidden, "forbidden");
        await OrgTeamHttp.AssertProblemAsync(await member.GetAsync("/api/guests"), HttpStatusCode.Forbidden, "forbidden");
    }

    private static async Task<JsonElement> RegistryAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/guests/search", new { });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<string> AddCollaboratorGivenNoPropertyAsync(Guid orgId)
    {
        var userId = await OrgTeamHttp.AddMemberAsync(factory, orgId, OrgRole.Collaborator, ["short-rent"]);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var member = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == userId);
        member.PropertyScope = PropertyScope.Selected;
        await db.SaveChangesAsync();
        return userId;
    }

    private static async Task<JsonElement> SearchAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/crm/guests/search", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static List<Guid> ProfileIds(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToList();

    private async Task<Guid> StayAsync(Guid orgId, Guid propertyId, Guid contactId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profileId = await db.GuestContacts.IgnoreQueryFilters()
            .Where(contact => contact.Id == contactId)
            .Select(contact => contact.GuestCrmProfileId)
            .SingleAsync();
        var guest = new Guest
        {
            OrgId = orgId,
            FirstName = "Anna",
            LastName = "Ospite",
            Email = $"{Guid.NewGuid():N}@example.com",
            GuestCrmProfileId = profileId,
        };
        db.Guests.Add(guest);
        db.Bookings.Add(new Booking
        {
            OrgId = orgId,
            PropertyId = propertyId,
            GuestId = guest.Id,
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(10),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(12),
            NumberOfGuests = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
            BasePrice = 200m,
            TotalPrice = 200m,
        });
        await db.SaveChangesAsync();
        return profileId!.Value;
    }

    private async Task<(Guid ProfileId, Contact Contact)> GuestWithStayAsync(
        Guid orgId, Guid propertyId, Guid? sharedProfileId = null, bool erasureRequested = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profileId = sharedProfileId ?? Guid.Empty;
        if (sharedProfileId is null)
        {
            var profile = NewProfile(orgId, propertyId);
            db.GuestCrmProfiles.Add(profile);
            profileId = profile.Id;
        }

        var guest = new Guest
        {
            OrgId = orgId,
            FirstName = "Bruno",
            LastName = "Ospite",
            Email = $"{Guid.NewGuid():N}@example.com",
            GuestCrmProfileId = profileId,
        };
        db.Guests.Add(guest);
        db.Bookings.Add(new Booking
        {
            OrgId = orgId,
            PropertyId = propertyId,
            GuestId = guest.Id,
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(20),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(22),
            NumberOfGuests = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
            BasePrice = 200m,
            TotalPrice = 200m,
        });
        await db.SaveChangesAsync();

        var address = $"ospite.{Guid.NewGuid():N}@example.com";
        var contact = await scope.ServiceProvider.GetRequiredService<ICrmContactService>().RecordConsentAsync(new CrmConsentInput(
            orgId,
            GuestContactChannel.Email,
            address,
            GuestContactOrigin.WelcomePage,
            ConsentCollectionFactory.MarketingVersion,
            GuestConsentSource.WelcomePage,
            GuestCrmProfileId: profileId,
            GuestId: guest.Id));
        Assert.NotNull(contact);

        if (erasureRequested)
        {
            var stored = await db.Guests.IgnoreQueryFilters().SingleAsync(g => g.Id == guest.Id);
            stored.ErasureRequested = true;
            await db.SaveChangesAsync();
        }

        return (profileId, new Contact(contact.Id, address));
    }

    private async Task<(Guid ProfileId, Contact Contact)> ImportedAtAsync(Guid orgId, Guid propertyId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profile = NewProfile(orgId, propertyId);
        db.GuestCrmProfiles.Add(profile);
        await db.SaveChangesAsync();

        var address = $"lista.{Guid.NewGuid():N}@example.com";
        var contact = await scope.ServiceProvider.GetRequiredService<ICrmContactService>().RecordConsentAsync(new CrmConsentInput(
            orgId,
            GuestContactChannel.Email,
            address,
            GuestContactOrigin.Imported,
            ConsentCollectionFactory.MarketingVersion,
            GuestConsentSource.HistoricalImport,
            GuestCrmProfileId: profile.Id,
            PropertyId: propertyId));
        Assert.NotNull(contact);
        return (profile.Id, new Contact(contact.Id, address));
    }

    private async Task<string> WelcomeTokenAsync(Guid orgId, Guid propertyId)
    {
        using var scope = factory.Services.CreateScope();
        var link = await scope.ServiceProvider.GetRequiredService<IPropertyWelcomeLinkService>().CreateOrGetAsync(orgId, propertyId, createdByUserId: null);
        return link.Link.Token;
    }

    private static string SendConfirmation(Guid contactId) => $"/api/crm/contacts/{contactId}/send-confirmation";

    private static string WelcomeLink(Guid propertyId, string suffix = "") => $"/api/properties/{propertyId}/welcome-link{suffix}";

    private async Task<World> NewWorldAsync()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var collaboratorId = await OrgTeamHttp.AddMemberAsync(factory, orgId, OrgRole.Collaborator, ["short-rent"]);
        var (otherOwnerId, otherOrgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var casaA = HostScopeScenario.NewProperty(orgId, ownerId, "Casa A");
        var casaB = HostScopeScenario.NewProperty(orgId, ownerId, "Casa B");
        var casaOfAnotherOrg = HostScopeScenario.NewProperty(otherOrgId, otherOwnerId, "Casa di un altro host");
        db.Properties.AddRange(casaA, casaB, casaOfAnotherOrg);

        var member = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == collaboratorId);
        member.PropertyScope = PropertyScope.Selected;
        db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = orgId, UserId = collaboratorId, PropertyId = casaA.Id });

        var profileA = NewProfile(orgId, casaA.Id);
        var profileB = NewProfile(orgId, casaB.Id);
        var profileOfAnotherOrg = NewProfile(otherOrgId, casaOfAnotherOrg.Id);
        db.GuestCrmProfiles.AddRange(profileA, profileB, profileOfAnotherOrg);
        await db.SaveChangesAsync();

        var contacts = scope.ServiceProvider.GetRequiredService<ICrmContactService>();
        return new World(
            orgId,
            ownerId,
            collaboratorId,
            casaA.Id,
            casaB.Id,
            casaOfAnotherOrg.Id,
            await ConsentAsync(contacts, orgId, profileA.Id, casaA.Id),
            await ConsentAsync(contacts, orgId, profileB.Id, casaB.Id),
            await ConsentAsync(contacts, orgId, null),
            await ConsentAsync(contacts, otherOrgId, profileOfAnotherOrg.Id, casaOfAnotherOrg.Id));
    }

    private static GuestCrmProfile NewProfile(Guid orgId, Guid propertyId) => new()
    {
        OrgId = orgId,
        CompositeKeyHash = Guid.NewGuid().ToString("N"),
        PropertyIdsJson = JsonSerializer.Serialize(new[] { propertyId }),
        TagsJson = "[]",
        FirstStayAt = DateTime.UtcNow,
        LastStayAt = DateTime.UtcNow,
    };

    private static async Task<Contact> ConsentAsync(
        ICrmContactService contacts, Guid orgId, Guid? profileId, Guid? propertyId = null, bool givenForAStay = false)
    {
        var address = $"ospite.{Guid.NewGuid():N}@example.com";
        var contact = await contacts.RecordConsentAsync(new CrmConsentInput(
            orgId,
            GuestContactChannel.Email,
            address,
            givenForAStay ? GuestContactOrigin.GuestPage : GuestContactOrigin.WelcomePage,
            ConsentCollectionFactory.MarketingVersion,
            givenForAStay ? GuestConsentSource.GuestPage : GuestConsentSource.WelcomePage,
            GuestCrmProfileId: profileId,
            PropertyId: propertyId));
        Assert.NotNull(contact);
        return new Contact(contact.Id, address);
    }

    private async Task<Contact> SeedEmailContactAsync(Guid orgId, int sentCount = 0, bool optedOut = false, bool givenForAStay = false)
    {
        using var scope = factory.Services.CreateScope();
        var contacts = scope.ServiceProvider.GetRequiredService<ICrmContactService>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var contact = await ConsentAsync(contacts, orgId, null, givenForAStay: givenForAStay);

        if (sentCount > 0)
        {
            var stored = await db.GuestContacts.IgnoreQueryFilters().SingleAsync(c => c.Id == contact.Id);
            stored.Confirmation = GuestContactConfirmation.Pending;
            stored.ConfirmationSentCount = sentCount;
            stored.ConfirmationSentAt = DateTime.UtcNow.AddDays(-1);
            await db.SaveChangesAsync();
        }

        if (optedOut)
            await contacts.WithdrawAsync(orgId, contact.Id, "unsubscribe", GuestConsentSource.GuestPage);

        return contact;
    }

    private async Task<Contact> SeedWhatsAppContactAsync(Guid orgId)
    {
        using var scope = factory.Services.CreateScope();
        var contacts = scope.ServiceProvider.GetRequiredService<ICrmContactService>();
        var phone = $"+39333{Random.Shared.Next(1_000_000, 9_999_999)}";
        var contact = await contacts.RecordConsentAsync(new CrmConsentInput(
            orgId,
            GuestContactChannel.WhatsApp,
            phone,
            GuestContactOrigin.GuestPage,
            ConsentCollectionFactory.MarketingVersion,
            GuestConsentSource.GuestPage));
        Assert.NotNull(contact);
        return new Contact(contact.Id, phone);
    }

    private async Task<string> AddAccountWithoutTeamAsync(Guid orgId)
    {
        var userId = $"auth0|crm-host-{Guid.NewGuid():N}";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = new User
        {
            Id = userId,
            Email = $"{Guid.NewGuid():N}@example.com",
            FirstName = "Account",
            LastName = "Senza team",
            OrgId = orgId,
            Role = UserRole.None,
            IsActive = true,
        };
        db.Users.Add(user);
        await HostOnboardingSeed.MarkOnboardedAsync(db, user, orgId, scope.ServiceProvider.GetRequiredService<ILegalDocumentService>());
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<IUserContextMembershipService>().GrantAsync(userId, [UserRole.PropertyOwner]);
        return userId;
    }

    private async Task<Guid> AddPropertyAsync(Guid orgId, string ownerId, string name)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var property = HostScopeScenario.NewProperty(orgId, ownerId, name);
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return property.Id;
    }
}
