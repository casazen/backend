using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class SegmentEditingHttpTests(MarketingWorkflowFactory factory) : IClassFixture<MarketingWorkflowFactory>
{
    private const string Segments = "/api/campaigns/segments";

    [Fact]
    public async Task Owner_ChangesNameAndRulesOfAGroup()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var id = await CreateAsync(client, "Ospiti di ritorno", Rule("totalStays", "greaterThan", 1));

        var updated = await client.PutAsJsonAsync($"{Segments}/{id}", new { name = "  Ospiti fedeli  ", condition = Rule("totalStays", "greaterThan", 3) });

        updated.EnsureSuccessStatusCode();
        var listed = (await client.GetFromJsonAsync<JsonElement>(Segments)).EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == id);
        Assert.Equal("Ospiti fedeli", listed.GetProperty("name").GetString());
        var rule = listed.GetProperty("condition").GetProperty("groups")[0].GetProperty("rules")[0];
        Assert.Equal("3", rule.GetProperty("value").ToString());
        Assert.Equal(0, listed.GetProperty("campaignCount").GetInt32());
    }

    [Fact]
    public async Task Update_RefusesAnInvalidNameOrRuleAndAnUnknownGroup()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var id = await CreateAsync(client, "Gruppo", Rule("totalStays", "greaterThan", 1));

        await OrgTeamHttp.AssertProblemAsync(
            await client.PutAsJsonAsync($"{Segments}/{id}", new { name = new string('x', GuestSegment.NameMaxLength + 1), condition = Rule("totalStays", "greaterThan", 1) }),
            HttpStatusCode.UnprocessableEntity, "segment_name_invalid");
        await OrgTeamHttp.AssertProblemAsync(
            await client.PostAsJsonAsync(Segments, new { name = new string('x', GuestSegment.NameMaxLength + 1), condition = Rule("totalStays", "greaterThan", 1) }),
            HttpStatusCode.UnprocessableEntity, "segment_name_invalid");
        await OrgTeamHttp.AssertProblemAsync(
            await client.PutAsJsonAsync($"{Segments}/{id}", new { name = "Gruppo", condition = Rule("passportNumber", "equals", "1") }),
            HttpStatusCode.BadRequest, "invalid_segment_rules");
        await OrgTeamHttp.AssertProblemAsync(
            await client.PutAsJsonAsync($"{Segments}/{Guid.NewGuid()}", new { name = "Gruppo", condition = Rule("totalStays", "greaterThan", 1) }),
            HttpStatusCode.UnprocessableEntity, "segment_not_found");
    }

    [Fact]
    public async Task Delete_RemovesAnUnusedGroupAndKeepsOneACampaignUses()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var unused = await CreateAsync(client, "Prova", Rule("totalStays", "greaterThan", 1));
        var used = await CreateAsync(client, "Usato", Rule("totalStays", "greaterThan", 1));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Campaigns.Add(new Campaign { OrgId = org, SegmentId = used, Subject = "Autunno", Body = "<p>Ciao</p>", Status = CampaignStatus.Draft });
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Segments}/{unused}")).StatusCode);
        await OrgTeamHttp.AssertProblemAsync(await client.DeleteAsync($"{Segments}/{used}"), HttpStatusCode.Conflict, "segment_in_use");

        var listed = (await client.GetFromJsonAsync<JsonElement>(Segments)).EnumerateArray().ToList();
        Assert.DoesNotContain(listed, s => s.GetProperty("id").GetGuid() == unused);
        var kept = listed.Single(s => s.GetProperty("id").GetGuid() == used);
        Assert.Equal(1, kept.GetProperty("campaignCount").GetInt32());
        Assert.Equal(1, kept.GetProperty("activeCampaignCount").GetInt32());
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.True(await db.Campaigns.IgnoreQueryFilters().AnyAsync(c => c.SegmentId == used));
        }
    }

    [Fact]
    public async Task Delete_RemovesAGroupOnlyAPostUsedAndKeepsThePost()
    {
        var team = await SeedCollaboratorOfCasaAAsync();
        using var client = factory.CreateAuthenticatedClient(team.Owner, roles: "PropertyOwner");
        var group = await CreateAsync(client, "Ospiti fedeli", Rule("totalStays", "greaterThan", 2));
        var post = new MarketingAsset { OrgId = team.Org, PropertyId = team.CasaA, SegmentId = group, Channel = "instagram", Subject = "Autunno", Body = "Vendemmia" };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.MarketingAssets.Add(post);
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, (await GroupsAsync(client))[group].GetProperty("contentCount").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Segments}/{group}")).StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var kept = await db.MarketingAssets.IgnoreQueryFilters().SingleAsync(a => a.Id == post.Id);
            Assert.Null(kept.SegmentId);
            Assert.Null(kept.DismissedAt);
        }
    }

    [Fact]
    public async Task Owner_KeepsSavingAndPreviewingAGroupThatNamesADeletedProperty()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var villa = HostScopeScenario.NewProperty(org, owner, "Villa Rosa");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Properties.Add(villa);
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var condition = Rule("propertyHistory", "in", new[] { villa.Id.ToString() });
        var id = await CreateAsync(client, "Ospiti di Villa Rosa", condition);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var deleted = await db.Properties.IgnoreQueryFilters().SingleAsync(p => p.Id == villa.Id);
            deleted.IsDeleted = true;
            deleted.DeletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        (await client.PutAsJsonAsync($"{Segments}/{id}", new { name = "Ospiti storici di Villa Rosa", condition })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"{Segments}/preview", new { condition })).EnsureSuccessStatusCode();
        (await client.GetAsync($"{Segments}/{id}/preview")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task CollaboratorOfSomeProperties_CannotChangeOrDeleteAGroupUsedOutsideTheirProperties()
    {
        var team = await SeedCollaboratorOfCasaAAsync();
        using var ownerClient = factory.CreateAuthenticatedClient(team.Owner, roles: "PropertyOwner");
        using var member = factory.CreateAuthenticatedClient(team.Collaborator, roles: "");
        var orgWide = await CreateAsync(ownerClient, "Tutti i ritorni", Rule("totalStays", "greaterThan", 1));
        var ofB = await CreateAsync(ownerClient, "Campagna di B", Rule("totalStays", "greaterThan", 2));
        var newsletter = await CreateAsync(ownerClient, "Newsletter", Rule("totalStays", "greaterThan", 0));
        var postOfB = await CreateAsync(ownerClient, "E-mail di B", Rule("totalStays", "greaterThan", 4));
        var ownOnly = await CreateAsync(ownerClient, "Solo Casa A", Rule("totalStays", "greaterThan", 3));
        var sentAtB = await CreateAsync(ownerClient, "Già inviata a B", Rule("totalStays", "greaterThan", 5));
        Dictionary<Guid, string> before;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Campaigns.AddRange(
                NewCampaign(team.Org, orgWide, null, CampaignStatus.Scheduled),
                NewCampaign(team.Org, ofB, team.CasaB, CampaignStatus.Approved),
                NewCampaign(team.Org, ownOnly, team.CasaA, CampaignStatus.Draft),
                NewCampaign(team.Org, ownOnly, team.CasaB, CampaignStatus.Sent),
                NewCampaign(team.Org, sentAtB, team.CasaB, CampaignStatus.Sent));
            db.MarketingAssets.Add(new MarketingAsset { OrgId = team.Org, PropertyId = team.CasaB, SegmentId = postOfB, Channel = "email", Subject = "Autunno", Body = "Vendemmia" });
            var settings = await db.MarketingStudioSettings.IgnoreQueryFilters().SingleOrDefaultAsync(s => s.OrgId == team.Org)
                ?? db.MarketingStudioSettings.Add(new MarketingStudioSettings { OrgId = team.Org }).Entity;
            settings.NewsletterJson = JsonSerializer.Serialize(new NewsletterPlan(newsletter, team.CasaA, Enabled: true), JsonSerializerOptions.Web);
            await db.SaveChangesAsync();
            before = await db.GuestSegments.IgnoreQueryFilters().Where(s => s.OrgId == team.Org).ToDictionaryAsync(s => s.Id, s => s.Name + s.ConditionJson);
        }

        var seen = await GroupsAsync(member);
        foreach (var shared in new[] { orgWide, ofB, newsletter, postOfB })
        {
            Assert.False(seen[shared].GetProperty("canEdit").GetBoolean());
            await OrgTeamHttp.AssertProblemAsync(
                await member.PutAsJsonAsync($"{Segments}/{shared}", new { name = "Cambiato", condition = Rule("totalStays", "greaterThan", 100) }),
                HttpStatusCode.Conflict, "segment_shared");
            await OrgTeamHttp.AssertProblemAsync(await member.DeleteAsync($"{Segments}/{shared}"), HttpStatusCode.Conflict, "segment_shared");
        }
        Assert.Equal(0, seen[orgWide].GetProperty("campaignCount").GetInt32());
        Assert.Equal(0, seen[ofB].GetProperty("activeCampaignCount").GetInt32());
        Assert.Equal(0, seen[postOfB].GetProperty("contentCount").GetInt32());
        Assert.True(seen[newsletter].GetProperty("usedByNewsletter").GetBoolean());
        Assert.True(seen[ownOnly].GetProperty("canEdit").GetBoolean());
        Assert.Equal(1, seen[ownOnly].GetProperty("campaignCount").GetInt32());
        Assert.Equal(1, seen[ownOnly].GetProperty("activeCampaignCount").GetInt32());
        Assert.True(seen[sentAtB].GetProperty("canEdit").GetBoolean());
        Assert.Equal(0, seen[sentAtB].GetProperty("campaignCount").GetInt32());

        (await member.PutAsJsonAsync($"{Segments}/{ownOnly}", new { name = "Ospiti fedeli di A", condition = Rule("totalStays", "greaterThan", 4) })).EnsureSuccessStatusCode();
        await OrgTeamHttp.AssertProblemAsync(await member.DeleteAsync($"{Segments}/{sentAtB}"), HttpStatusCode.Conflict, "segment_in_use");

        var ownerView = await GroupsAsync(ownerClient);
        Assert.All(ownerView.Values, group => Assert.True(group.GetProperty("canEdit").GetBoolean()));
        Assert.Equal(2, ownerView[ownOnly].GetProperty("campaignCount").GetInt32());
        Assert.Equal(1, ownerView[orgWide].GetProperty("campaignCount").GetInt32());
        Assert.Equal(1, ownerView[postOfB].GetProperty("contentCount").GetInt32());
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var after = await db.GuestSegments.IgnoreQueryFilters().Where(s => s.OrgId == team.Org).ToDictionaryAsync(s => s.Id, s => s.Name + s.ConditionJson);
            Assert.All(new[] { orgWide, ofB, newsletter, postOfB, sentAtB }, id => Assert.Equal(before[id], after[id]));
            Assert.NotEqual(before[ownOnly], after[ownOnly]);
        }
    }

    [Fact]
    public async Task CollaboratorOfSomeProperties_DoesNotSeeOrUseAGroupNamingAnotherProperty()
    {
        var team = await SeedCollaboratorOfCasaAAsync();
        using var ownerClient = factory.CreateAuthenticatedClient(team.Owner, roles: "PropertyOwner");
        using var member = factory.CreateAuthenticatedClient(team.Collaborator, roles: "");
        var (casaA, casaB) = (team.CasaA, team.CasaB);
        await CreateAsync(ownerClient, "Tutti i ritorni", Rule("totalStays", "greaterThan", 1));
        await CreateAsync(ownerClient, "Ospiti di A", Rule("propertyHistory", "in", new[] { casaA.ToString() }));
        var ofB = await CreateAsync(ownerClient, "Ospiti di B", Rule("propertyHistory", "in", new[] { casaB.ToString() }));

        Assert.Equal(3, await CountGroupsAsync(ownerClient, "Tutti i ritorni", "Ospiti di A", "Ospiti di B"));
        Assert.Equal(2, await CountGroupsAsync(member, "Tutti i ritorni", "Ospiti di A", "Ospiti di B"));
        var namingB = Rule("propertyHistory", "in", new[] { casaB.ToString() });
        await OrgTeamHttp.AssertProblemAsync(await member.PostAsJsonAsync(Segments, new { name = "B", condition = namingB }), HttpStatusCode.BadRequest, "invalid_segment_rules");
        await OrgTeamHttp.AssertProblemAsync(await member.PostAsJsonAsync($"{Segments}/preview", new { condition = namingB }), HttpStatusCode.BadRequest, "invalid_segment_rules");
        await OrgTeamHttp.AssertProblemAsync(await member.PutAsJsonAsync($"{Segments}/{ofB}", new { name = "B", condition = Rule("totalStays", "greaterThan", 1) }),
            HttpStatusCode.UnprocessableEntity, "segment_not_found");
        await OrgTeamHttp.AssertProblemAsync(await member.DeleteAsync($"{Segments}/{ofB}"), HttpStatusCode.UnprocessableEntity, "segment_not_found");
    }

    private sealed record Team(string Owner, Guid Org, string Collaborator, Guid CasaA, Guid CasaB);

    private async Task<Team> SeedCollaboratorOfCasaAAsync()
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
        return new Team(owner, org, collaborator, casaA.Id, casaB.Id);
    }

    private static Campaign NewCampaign(Guid org, Guid segment, Guid? property, CampaignStatus status) =>
        new() { OrgId = org, SegmentId = segment, PropertyId = property, Subject = "Autunno", Body = "<p>Ciao</p>", Status = status };

    private static async Task<Dictionary<Guid, JsonElement>> GroupsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(Segments)).EnumerateArray().ToDictionary(s => s.GetProperty("id").GetGuid());

    private static async Task<int> CountGroupsAsync(HttpClient client, params string[] names) =>
        (await client.GetFromJsonAsync<JsonElement>(Segments)).EnumerateArray().Count(s => names.Contains(s.GetProperty("name").GetString()));

    private static async Task<Guid> CreateAsync(HttpClient client, string name, object condition)
    {
        var response = await client.PostAsJsonAsync(Segments, new { name, condition });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static object Rule(string fieldId, string @operator, object value) =>
        new { version = "1.0", groups = new[] { new { @operator = "AND", rules = new[] { new { fieldId, @operator, value } } } } };
}
