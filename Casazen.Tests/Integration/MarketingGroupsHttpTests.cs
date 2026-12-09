using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class MarketingInsightsFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CrmMarketing"] = "true",
            ["Features:MarketingAudienceInsights"] = "true",
        }));
    }
}

public class MarketingGroupsHttpTests(MarketingInsightsFactory factory) : IClassFixture<MarketingInsightsFactory>
{
    private const string Segments = "/api/campaigns/segments";

    [Fact]
    public async Task Groups_ListTheSystemGroupsInTheLanguageOfTheCaller_AndKeepThemReadOnly()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var casa = await factory.SeedPropertyAsync(owner);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        var italian = await GroupsAsync(client, "it");
        var english = await GroupsAsync(client, "en");

        var recent = italian.Single(g => g.GetProperty("systemKey").GetString() == "recent60");
        Assert.Equal("Ospiti degli ultimi 60 giorni", recent.GetProperty("name").GetString());
        Assert.True(recent.GetProperty("isSystem").GetBoolean());
        Assert.False(recent.GetProperty("canEdit").GetBoolean());
        Assert.Equal(MarketingSystemSegments.ThemeMoment, recent.GetProperty("theme").GetString());
        Assert.Equal("Guests of the last 60 days", english.Single(g => g.GetProperty("systemKey").GetString() == "recent60").GetProperty("name").GetString());
        var home = english.Single(g => g.GetProperty("systemKey").GetString() == MarketingSystemSegments.PropertyKey(casa.Id));
        Assert.Equal($"Guests of {casa.Name}", home.GetProperty("name").GetString());
        Assert.Equal(MarketingSystemSegments.Fixed.Count + 1, italian.Count(g => g.GetProperty("isSystem").GetBoolean()));
        Assert.Equal(italian.Select(g => g.GetProperty("id").GetGuid()).Order(), english.Select(g => g.GetProperty("id").GetGuid()).Order());

        var id = recent.GetProperty("id").GetGuid();
        await OrgTeamHttp.AssertProblemAsync(
            await client.PutAsJsonAsync($"{Segments}/{id}", new { name = "Mio", condition = Rule("totalStays", "greaterThan", 1) }),
            HttpStatusCode.Conflict, "segment_system_readonly");
        await OrgTeamHttp.AssertProblemAsync(await client.DeleteAsync($"{Segments}/{id}"), HttpStatusCode.Conflict, "segment_system_readonly");

        var detail = await client.GetFromJsonAsync<JsonElement>($"{Segments}/{id}");
        Assert.Equal("recent60", detail.GetProperty("systemKey").GetString());
        await OrgTeamHttp.AssertProblemAsync(await client.GetAsync($"{Segments}/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "segment_not_found");
    }

    [Fact]
    public async Task Preview_GivesTheReasonsThatAddUpToTheSelectedGuests()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        await SeedAudienceAsync(org);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var condition = Rule("totalStays", "greaterThan", 0);

        var response = await client.PostAsJsonAsync($"{Segments}/preview", new { condition });

        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<JsonElement>();
        var reasons = preview.GetProperty("reasons").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
        Assert.Equal(4, reasons.Values.Sum());
        Assert.Equal(4, preview.GetProperty("matching").GetInt32());
        Assert.Equal(1, preview.GetProperty("count").GetInt32());
        Assert.Equal(1, reasons[CrmContactRules.ReasonReachable]);
        Assert.Equal(1, reasons[CrmContactRules.ReasonNotConfirmed]);
        Assert.Equal(1, reasons[CrmContactRules.ReasonTestAddress]);
        Assert.Equal(1, reasons[CrmContactRules.ReasonNoEmail]);
        Assert.Contains(preview.GetProperty("consentCollectionActive").ValueKind, new[] { JsonValueKind.True, JsonValueKind.False });
    }

    [Fact]
    public async Task Members_OfAGroup_CarryTheirReason_AndTheOneToConfirmCanBeAskedAgain()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var audience = await SeedAudienceAsync(org);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var created = await client.PostAsJsonAsync(Segments, new { name = "Ospiti", condition = Rule("totalStays", "greaterThan", 0) });
        created.EnsureSuccessStatusCode();
        var segmentId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var all = await client.GetFromJsonAsync<JsonElement>($"/api/crm/guests?segmentId={segmentId}&pageSize=50");
        var waiting = await client.GetFromJsonAsync<JsonElement>($"/api/crm/guests?segmentId={segmentId}&audienceReason=not_confirmed");

        var reasons = all.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid(), i => i.GetProperty("audienceReason").GetString());
        Assert.Equal(4, reasons.Count);
        Assert.Equal(CrmContactRules.ReasonReachable, reasons[audience.Reachable]);
        Assert.Equal(CrmContactRules.ReasonTestAddress, reasons[audience.Demo]);
        var item = Assert.Single(waiting.GetProperty("items").EnumerateArray());
        Assert.Equal(audience.Waiting, item.GetProperty("id").GetGuid());
        Assert.True(item.GetProperty("canRequestConfirmation").GetBoolean());
        Assert.Equal(audience.WaitingContact, item.GetProperty("bestEmailContactId").GetGuid());
        Assert.False(all.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == audience.Reachable)
            .GetProperty("canRequestConfirmation").GetBoolean());
    }

    [Fact]
    public async Task InsightFields_AreAccepted_AndTheBulkConfirmationStaysOffWithoutItsFlag()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        var created = await client.PostAsJsonAsync(Segments, new { name = "Famiglie d'estate", condition = Rule("tripType", "in", new[] { "family" }) });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var fields = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/fields");

        Assert.Contains(fields.EnumerateArray(), f => f.GetProperty("fieldId").GetString() == "tripType");
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Segments}/{id}/request-confirmations", null)).StatusCode);
    }

    [Fact]
    public async Task Collaborator_SeesTheSystemGroupsOfTheHomesInScopeOnly()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var collaborator = await OrgTeamHttp.AddMemberAsync(factory, org, OrgRole.Collaborator, ["short-rent"]);
        var casaA = HostScopeScenario.NewProperty(org, owner, "Casa A");
        var casaB = HostScopeScenario.NewProperty(org, owner, "Casa B");
        Guid memberId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Properties.AddRange(casaA, casaB);
            var row = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.OrgId == org && m.UserId == collaborator);
            row.PropertyScope = PropertyScope.Selected;
            memberId = row.Id;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = org, UserId = collaborator, PropertyId = casaA.Id });
            await db.SaveChangesAsync();
        }
        using var ownerClient = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        (await ownerClient.PutAsJsonAsync($"/api/orgs/me/members/{memberId}/marketing", new { enabled = true })).EnsureSuccessStatusCode();
        using var member = factory.CreateAuthenticatedClient(collaborator, roles: "");

        var ownerKeys = (await GroupsAsync(ownerClient, "it")).Select(g => g.GetProperty("systemKey").GetString()).ToHashSet();
        var memberKeys = (await GroupsAsync(member, "it")).Select(g => g.GetProperty("systemKey").GetString()).ToHashSet();

        Assert.Contains(MarketingSystemSegments.PropertyKey(casaB.Id), ownerKeys);
        Assert.Contains(MarketingSystemSegments.PropertyKey(casaA.Id), memberKeys);
        Assert.DoesNotContain(MarketingSystemSegments.PropertyKey(casaB.Id), memberKeys);
        Assert.Contains("families", memberKeys);
    }

    private sealed record Audience(Guid Reachable, Guid Waiting, Guid WaitingContact, Guid Demo, Guid Silent);

    private async Task<Audience> SeedAudienceAsync(Guid org)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reachable = CampaignServiceTests.AddContact(db, org, $"{Guid.NewGuid():N}@{CampaignServiceTests.GuestDomain}");
        var waiting = CampaignServiceTests.AddContact(db, org, $"{Guid.NewGuid():N}@{CampaignServiceTests.GuestDomain}", confirmed: false);
        var demo = CampaignServiceTests.AddContact(db, org, $"{Guid.NewGuid():N}@example.com");
        var silent = new GuestCrmProfile { OrgId = org, CompositeKeyHash = Guid.NewGuid().ToString("N") };
        db.GuestCrmProfiles.Add(silent);
        foreach (var profile in new[] { reachable, waiting, demo, silent })
            profile.TotalStays = 1;
        var waitingContact = db.GuestContacts.Local.Single(c => c.GuestCrmProfileId == waiting.Id);
        waitingContact.Origin = GuestContactOrigin.CheckIn;
        await db.SaveChangesAsync();
        return new Audience(reachable.Id, waiting.Id, waitingContact.Id, demo.Id, silent.Id);
    }

    private static async Task<List<JsonElement>> GroupsAsync(HttpClient client, string language)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Segments);
        request.Headers.AcceptLanguage.ParseAdd(language);
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
    }

    private static object Rule(string fieldId, string @operator, object value) =>
        new { version = "1.0", groups = new[] { new { @operator = "AND", rules = new[] { new { fieldId, @operator, value } } } } };
}

public sealed class MarketingGroupConfirmationFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CrmMarketing"] = "true",
            ["Features:MarketingAudienceInsights"] = "true",
            ["Features:MarketingImportConfirmation"] = "true",
            ["Features:CheckInSoftOptIn"] = "true",
        }));
    }
}

/// <summary>
/// With the soft opt-in of the stay on, the confirmation asked at once for a group writes only to the leads that wait for it (an address of the
/// welcome page or of an imported list).
/// An address given for a booking or a stay (the soft opt-in of the guest who booked, a consent of the check-in or of the guest page) reaches
/// the campaign with no confirmation, so the group never asks it one, even when its row says «pending» from before that rule.
/// </summary>
public class MarketingGroupConfirmationHttpTests(MarketingGroupConfirmationFactory factory) : IClassFixture<MarketingGroupConfirmationFactory>
{
    private const string Segments = "/api/campaigns/segments";

    [Fact]
    public async Task RequestConfirmations_SkipsTheAddressesGivenForAStay_AndAsksOnlyTheLead()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        Guid lead;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            lead = AddMember(db, org, GuestContactOrigin.WelcomePage, GuestContactLegalBasis.Consent, GuestConsentSource.WelcomePage);
            AddMember(db, org, GuestContactOrigin.CheckIn, GuestContactLegalBasis.SoftOptIn, GuestConsentSource.GuestPortal);
            AddMember(db, org, GuestContactOrigin.CheckIn, GuestContactLegalBasis.Consent, GuestConsentSource.GuestPortal);
            AddMember(db, org, GuestContactOrigin.GuestPage, GuestContactLegalBasis.Consent, GuestConsentSource.GuestPage, GuestContactConfirmation.Pending);
            AddMember(db, org, GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, GuestConsentSource.BookingCheckout);
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var created = await client.PostAsJsonAsync(Segments, new { name = "Ospiti", condition = Rule("totalStays", "greaterThan", 0) });
        created.EnsureSuccessStatusCode();
        var segmentId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var preview = await (await client.PostAsJsonAsync($"{Segments}/preview", new { condition = Rule("totalStays", "greaterThan", 0) }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var asked = await client.PostAsync($"{Segments}/{segmentId}/request-confirmations", null);

        Assert.Equal(4, preview.GetProperty("count").GetInt32());
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        var answer = await asked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((1, 0), (answer.GetProperty("queued").GetInt32(), answer.GetProperty("remaining").GetInt32()));
        var members = await client.GetFromJsonAsync<JsonElement>($"/api/crm/guests?segmentId={segmentId}&pageSize=50");
        Assert.Equal(
            [lead],
            members.GetProperty("items").EnumerateArray()
                .Where(item => item.GetProperty("canRequestConfirmation").GetBoolean())
                .Select(item => item.GetProperty("id").GetGuid())
                .ToArray());
    }

    private static Guid AddMember(
        AppDbContext db,
        Guid org,
        GuestContactOrigin origin,
        GuestContactLegalBasis basis,
        GuestConsentSource source,
        GuestContactConfirmation confirmation = GuestContactConfirmation.Unconfirmed)
    {
        var profile = CampaignServiceTests.AddContact(db, org, $"{Guid.NewGuid():N}@{CampaignServiceTests.GuestDomain}", confirmed: false);
        profile.TotalStays = 1;
        var contact = db.GuestContacts.Local.Single(c => c.GuestCrmProfileId == profile.Id);
        contact.Origin = origin;
        contact.LegalBasis = basis;
        contact.ConsentSource = source;
        contact.BasisVersion = "testo-2026-12";
        contact.Confirmation = confirmation;
        return profile.Id;
    }

    private static object Rule(string fieldId, string @operator, object value) =>
        new { version = "1.0", groups = new[] { new { @operator = "AND", rules = new[] { new { fieldId, @operator, value } } } } };
}

/// <summary>While MarketingAudienceInsights is off nothing of the system groups and of the new fields shows.</summary>
public class MarketingGroupsFlagOffHttpTests(MarketingWorkflowFactory factory) : IClassFixture<MarketingWorkflowFactory>
{
    private const string Segments = "/api/campaigns/segments";

    [Fact]
    public async Task WithTheFlagOff_NoSystemGroupNoInsightFieldNoDetail()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        await factory.SeedPropertyAsync(owner);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.GuestSegments.Add(new GuestSegment { OrgId = org, Name = "Ospiti degli ultimi 60 giorni", SystemKey = "recent60", ConditionJson = MarketingSystemSegments.Find("recent60")!.ConditionJson });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var groups = await client.GetFromJsonAsync<JsonElement>(Segments);
        var fields = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/fields");
        var condition = new { version = "1.0", groups = new[] { new { @operator = "AND", rules = new[] { new { fieldId = "tripType", @operator = "in", value = new[] { "family" } } } } } };

        Assert.DoesNotContain(groups.EnumerateArray(), g => g.GetProperty("isSystem").GetBoolean());
        Assert.DoesNotContain(fields.EnumerateArray(), f => f.GetProperty("fieldId").GetString() == "tripType");
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsJsonAsync(Segments, new { name = "Famiglie", condition }), HttpStatusCode.BadRequest, "invalid_segment_rules");
        await OrgTeamHttp.AssertProblemAsync(await client.PostAsJsonAsync($"{Segments}/preview", new { condition }), HttpStatusCode.BadRequest, "invalid_segment_rules");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Segments}/{Guid.NewGuid()}")).StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.GuestSegments.IgnoreQueryFilters().CountAsync(s => s.OrgId == org && s.SystemKey != null));
        }
    }
}
