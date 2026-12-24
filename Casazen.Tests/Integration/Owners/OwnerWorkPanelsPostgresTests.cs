using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Owners;

public sealed class OwnerWorkPanelsFactory : OrgSettingsPanelsFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:DashboardTodayCards"] = "true",
        }));
    }
}

public class OwnerWorkPanelsPostgresTests(OwnerWorkPanelsFactory factory, OrgSettingsPanelsFactory flagOff)
    : IClassFixture<OwnerWorkPanelsFactory>, IClassFixture<OrgSettingsPanelsFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Ask_ByTheAgency_WritesOnce_AndTheOthersCannot()
    {
        var agency = await AgencyAsync(factory);
        var other = await AgencyAsync(factory);
        using var accountant = factory.CreateAuthenticatedClient(
            await OrgTeamHttp.AddMemberAsync(factory, agency.Property.OrgId, OrgRole.Accountant, ["short-rent"]));

        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(other.Client, agency)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await AskAsync(accountant, agency)).StatusCode);
        Assert.Equal(0, await ConversationsAsync(agency));

        var first = await AskAsync(agency.Client, agency);
        var second = await AskAsync(agency.Client, agency);

        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        Assert.False((await OrgSettingsPanelsFactory.JsonAsync(first)).GetProperty("alreadyAsked").GetBoolean());
        Assert.True((await OrgSettingsPanelsFactory.JsonAsync(second)).GetProperty("alreadyAsked").GetBoolean());
        Assert.Equal(1, await ConversationsAsync(agency));
    }

    [PostgresFact]
    public async Task Notice_OfAnotherOrg_IsNotFound_AndAMemberWithoutTheRightIsRefused()
    {
        var agency = await AgencyAsync(factory);
        var other = await AgencyAsync(factory);
        using var accountant = factory.CreateAuthenticatedClient(
            await OrgTeamHttp.AddMemberAsync(factory, agency.Property.OrgId, OrgRole.Accountant, ["short-rent"]));
        var url = $"/api/owner-accounting/versions/{await SeedStatementAsync(agency)}/notice";

        Assert.Equal(HttpStatusCode.OK, (await agency.Client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PostAsJsonAsync(url, new { message = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accountant.PostAsJsonAsync(url, new { message = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await agency.Client.PostAsJsonAsync(url, new { message = new string('x', 1001) })).StatusCode);
    }

    [PostgresFact]
    public async Task CalendarAddress_OfAnotherOrgOrOfAHouseOutOfScope_IsNotReplaced()
    {
        const string newUrl = "https://calendar.example.com/new.ics";
        var agency = await AgencyAsync(factory);
        var other = await AgencyAsync(factory);
        var feedId = await SeedFeedAsync(agency);
        var collaboratorId = await OrgTeamHttp.AddMemberAsync(factory, agency.Property.OrgId, OrgRole.Collaborator, ["short-rent"]);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == collaboratorId)).PropertyScope = PropertyScope.Selected;
            await db.SaveChangesAsync();
        }

        using var collaborator = factory.CreateAuthenticatedClient(collaboratorId);
        var url = $"/api/properties/{agency.Property.Id}/ical/feeds/{feedId}/url";

        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.PutAsJsonAsync($"/api/properties/{other.Property.Id}/ical/feeds/{feedId}/url", new { importUrl = newUrl })).StatusCode);
        Assert.False((await other.Client.PutAsJsonAsync(url, new { importUrl = newUrl })).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.PutAsJsonAsync(url, new { importUrl = newUrl })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await agency.Client.PutAsJsonAsync(url, new { importUrl = "https://127.0.0.1/new.ics" })).StatusCode);
        Assert.NotEqual(newUrl, await AddressAsync(feedId));

        var replaced = await agency.Client.PutAsJsonAsync(url, new { importUrl = newUrl });
        Assert.True(replaced.StatusCode == HttpStatusCode.Accepted, await replaced.Content.ReadAsStringAsync());
        Assert.Equal(newUrl, await AddressAsync(feedId));
    }

    [PostgresFact]
    public async Task FlagOff_NothingAnswers()
    {
        var agency = await AgencyAsync(flagOff);

        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(agency.Client, agency)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agency.Client.GetAsync($"/api/owner-accounting/versions/{Guid.NewGuid()}/notice")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agency.Client.PutAsJsonAsync(
            $"/api/properties/{agency.Property.Id}/ical/feeds/{Guid.NewGuid()}/url", new { importUrl = "https://calendar.example.com/a.ics" })).StatusCode);
    }

    private static Task<HttpResponseMessage> AskAsync(HttpClient client, Agency agency) =>
        client.PostAsJsonAsync("/api/owner-collaboration/ask", new { ownerId = agency.OwnerId, topic = "general", subject = "Dati fiscali", body = "Ci mandi i tuoi dati fiscali?" });

    private async Task<int> ConversationsAsync(Agency agency)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OwnerConversations.IgnoreQueryFilters().CountAsync(c => c.PropertyOwnerId == agency.OwnerId);
    }

    private async Task<string?> AddressAsync(Guid feedId)
    {
        using var scope = factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<AppDbContext>().PropertyICalFeeds.IgnoreQueryFilters().AsNoTracking().SingleAsync(f => f.Id == feedId)).ImportUrl;
    }

    private async Task<Guid> SeedFeedAsync(Agency agency)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var feed = new PropertyICalFeed { PropertyId = agency.Property.Id, OrgId = agency.Property.OrgId, ImportUrl = "https://calendar.example.com/old.ics" };
        db.PropertyICalFeeds.Add(feed);
        await db.SaveChangesAsync();
        return feed.Id;
    }

    private async Task<Guid> SeedStatementAsync(Agency agency)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var publishedAt = new DateTime(2026, 10, 2, 8, 0, 0, DateTimeKind.Utc);
        var version = new OwnerStatementVersion
        {
            OrgId = agency.Property.OrgId,
            PropertyOwnerId = agency.OwnerId,
            PeriodYear = 2026,
            PeriodMonth = 9,
            VersionNumber = 1,
            Status = OwnerStatementVersionStatus.Published,
            Currency = "EUR",
            CutoffAt = publishedAt,
            EntriesSha256 = new string('a', OwnerStatementVersion.HashLength),
            PublishedAt = publishedAt,
            CreatedAt = publishedAt,
        };
        db.OwnerStatementVersions.Add(version);
        await db.SaveChangesAsync();
        return version.Id;
    }

    private static async Task<Agency> AgencyAsync(OrgSettingsPanelsFactory host)
    {
        var hostId = $"auth0|owner-panels-{Guid.NewGuid():N}";
        var property = await host.SeedPropertyAsync(hostId, paidTier: PlanTier.Agency);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = new PropertyOwner { OrgId = property.OrgId, FirstName = "Ivo", LastName = "Test", Email = $"{Guid.NewGuid():N}@example.com" };
        db.PropertyOwners.Add(owner);
        await db.SaveChangesAsync();
        return new Agency(host.CreateAuthenticatedClient(hostId, Manager), property, owner.Id);
    }

    private sealed record Agency(HttpClient Client, Property Property, Guid OwnerId);
}
