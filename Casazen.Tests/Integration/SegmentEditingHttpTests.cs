using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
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
    public async Task CollaboratorOfSomeProperties_DoesNotSeeOrUseAGroupNamingAnotherProperty()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var collaborator = await OrgTeamHttp.AddMemberAsync(factory, org, OrgRole.Collaborator, ["short-rent"]);
        Property casaA, casaB;
        Guid memberId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            casaA = HostScopeScenario.NewProperty(org, owner, "Casa A");
            casaB = HostScopeScenario.NewProperty(org, owner, "Casa B");
            db.Properties.AddRange(casaA, casaB);
            var row = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.OrgId == org && m.UserId == collaborator);
            row.PropertyScope = PropertyScope.Selected;
            memberId = row.Id;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = org, UserId = collaborator, PropertyId = casaA.Id });
            await db.SaveChangesAsync();
        }

        using var ownerClient = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var member = factory.CreateAuthenticatedClient(collaborator, roles: "");
        (await ownerClient.PutAsJsonAsync($"/api/orgs/me/members/{memberId}/marketing", new { enabled = true })).EnsureSuccessStatusCode();
        await CreateAsync(ownerClient, "Tutti i ritorni", Rule("totalStays", "greaterThan", 1));
        await CreateAsync(ownerClient, "Ospiti di A", Rule("propertyHistory", "in", new[] { casaA.Id.ToString() }));
        var ofB = await CreateAsync(ownerClient, "Ospiti di B", Rule("propertyHistory", "in", new[] { casaB.Id.ToString() }));

        Assert.Equal(3, await CountGroupsAsync(ownerClient, "Tutti i ritorni", "Ospiti di A", "Ospiti di B"));
        Assert.Equal(2, await CountGroupsAsync(member, "Tutti i ritorni", "Ospiti di A", "Ospiti di B"));
        var namingB = Rule("propertyHistory", "in", new[] { casaB.Id.ToString() });
        await OrgTeamHttp.AssertProblemAsync(await member.PostAsJsonAsync(Segments, new { name = "B", condition = namingB }), HttpStatusCode.BadRequest, "invalid_segment_rules");
        await OrgTeamHttp.AssertProblemAsync(await member.PostAsJsonAsync($"{Segments}/preview", new { condition = namingB }), HttpStatusCode.BadRequest, "invalid_segment_rules");
        await OrgTeamHttp.AssertProblemAsync(await member.PutAsJsonAsync($"{Segments}/{ofB}", new { name = "B", condition = Rule("totalStays", "greaterThan", 1) }),
            HttpStatusCode.UnprocessableEntity, "segment_not_found");
        await OrgTeamHttp.AssertProblemAsync(await member.DeleteAsync($"{Segments}/{ofB}"), HttpStatusCode.UnprocessableEntity, "segment_not_found");
    }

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
