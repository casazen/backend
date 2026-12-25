using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Tests.Integration.Agents.Portals;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>The Builder where some sites can be connected. No page is opened: the site is only named.</summary>
public sealed class ConnectedSitesFactory : AgentBuilderFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { [$"Features:{FeatureFlags.AgentBrowser}"] = "true" }));
        builder.ConfigureTestServices(services => services.AddSingleton<IPortalCardSource, FakePortalCards>());
    }
}

public sealed class AgentPortalStepsPostgresTests(ConnectedSitesFactory factory) : AgentBuilderTestBase(factory), IClassFixture<ConnectedSitesFactory>
{
    private const string Reads = $"{FakePortalCards.Key}/{FakePortalCards.Read}";

    private const string Sends = $"{FakePortalCards.Key}/{FakePortalCards.Submit}";

    [PostgresFact]
    public async Task HandingOverWhatTheSiteDoes_MakesAFlowThatLooksAtItEveryEvening()
    {
        var world = await WorldAsync(withCleaning: false);
        await ConnectAsync(world, connection => connection.Label = "Portale di Ettore Belfiore");
        var script = Thinks(
            Understood("automation", "Controllare ogni sera le presenze inviate", starts: ["schedule"]),
            Flow("Presenze della sera", "Ogni sera guarda le presenze sul sito.", [Site("guarda", Reads)], [At("21:00")]));

        var proposal = await StartAsync(Client(world.OwnerId), "Controlla ogni sera «Presenze inviate» su Portale di prova e avvisami se qualcosa non va");

        Assert.Equal("proposal", StatusOf(proposal));
        Assert.Equal(["browser"], KindsOf(proposal));
        Assert.Equal(Reads, Assert.Single(AgentFlowDefinition.Parse(DefinitionOf(proposal)).Steps).Target);
        var read = Assert.Single(script.Requests[1].System.Split('\n'), line => line.StartsWith($"- {Reads}:", StringComparison.Ordinal));
        Assert.All(new[] { "«Presenze inviate»", "«Portale di prova»" }, name => Assert.Contains(name, read, StringComparison.Ordinal));
        Assert.DoesNotContain("Belfiore", string.Concat(Factory.Mind.Sent), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Operation_ThatNobodyAllowed_IsNoTarget()
    {
        var world = await WorldAsync(withCleaning: false);
        await ConnectAsync(world);

        Assert.Equal([Reads], await TargetsAsync(world.OrgId, world.OwnerId));

        await ConnectAsync(world, connection => connection.AllowedOperations = [FakePortalCards.Read, FakePortalCards.Submit, "inventata"]);
        Assert.Equal(new[] { Reads, Sends }.Order(StringComparer.Ordinal), await TargetsAsync(world.OrgId, world.OwnerId));
    }

    [PostgresTheory]
    [InlineData(PortalConnectionStatus.Draft)]
    [InlineData(PortalConnectionStatus.Testing)]
    [InlineData(PortalConnectionStatus.Blocked)]
    [InlineData(PortalConnectionStatus.Revoked)]
    public async Task Site_ThatDoesNotWorkNow_IsNoTarget(PortalConnectionStatus status)
    {
        var world = await WorldAsync(withCleaning: false);
        await ConnectAsync(world, connection => connection.Status = status);

        Assert.Empty(await TargetsAsync(world.OrgId, world.OwnerId));
    }

    [PostgresFact]
    public async Task Site_OfAnotherClientOrThatNobodyTried_IsNoTarget()
    {
        var (world, other) = (await WorldAsync(withCleaning: false), await WorldAsync(withCleaning: false));
        await ConnectAsync(world);
        await ConnectAsync(other, connection => connection.PortalKey = "ross1000-lombardia");

        Assert.Empty(await TargetsAsync(other.OrgId, other.OwnerId));
        Assert.Empty(await TargetsAsync(world.OrgId, other.OwnerId));
    }

    [PostgresFact]
    public async Task Site_OfHousesThisPersonDoesNotReach_IsNoTarget()
    {
        var world = await WorldAsync(withCleaning: false);
        var member = await OrgTeamHttp.AddMemberAsync(Factory, world.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await Factory.WithDbAsync(async db =>
        {
            var row = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(known => known.OrgId == world.OrgId && known.UserId == member);
            row.PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = world.OrgId, UserId = member, PropertyId = world.Navigli.Id });
            await db.SaveChangesAsync();
        });
        await ConnectAsync(world, connection => connection.PropertyIds = [world.Trastevere.Id]);

        Assert.Empty(await TargetsAsync(world.OrgId, member));
        Assert.Equal([Reads], await TargetsAsync(world.OrgId, world.OwnerId));

        await ConnectAsync(world, connection => connection.PropertyIds = [world.Navigli.Id]);
        Assert.Equal([Reads], await TargetsAsync(world.OrgId, member));
    }

    private Task ConnectAsync(BuilderWorld world, Action<PortalConnection>? change = null) => Factory.WithDbAsync(async db =>
    {
        var connection = new PortalConnection
        {
            OrgId = world.OrgId,
            PortalKey = FakePortalCards.Key,
            Label = "Portale di prova",
            AccessKind = PortalAccessKind.Password,
            Status = PortalConnectionStatus.Connected,
            AllowedOperations = [FakePortalCards.Read],
            CreatedByUserId = world.OwnerId,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        change?.Invoke(connection);
        db.PortalConnections.Add(connection);
        await db.SaveChangesAsync();
    });

    private Task<string[]> TargetsAsync(Guid orgId, string userId) => InOrgAsync<string[]>(orgId, async services =>
        [.. (await services.GetServices<IAgentStepTargets>().OfType<PortalStepTargets>().Single().ListAsync(orgId, userId, CancellationToken.None)).Select(target => target.Target)]);
}
