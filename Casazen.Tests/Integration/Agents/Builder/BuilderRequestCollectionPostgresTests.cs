using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Agents.Builder;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>The requests of <see cref="BuilderRequests"/> with answers written by hand. They prove what the code does with a model that is right, wrong or on the side of who writes: how well a real model understands is measured by <see cref="BuilderRequestCollectionLiveTests"/>.</summary>
public class BuilderRequestCollectionPostgresTests(AgentBuilderFactory factory) : AgentBuilderTestBase(factory), IClassFixture<AgentBuilderFactory>
{
    private const int MostOfTheConversation = 1_000;

    public static IEnumerable<object[]> Ids => BuilderRequests.All.Select(request => new object[] { request.Id });

    [Fact]
    public void Collection_HasEnoughRequestsOfEveryKind()
    {
        var byKind = BuilderRequests.All.GroupBy(request => request.Id[..request.Id.LastIndexOf('-')]).ToDictionary(group => group.Key, group => group.Count());

        Assert.True(BuilderRequests.All.Count >= 40);
        Assert.Equal(BuilderRequests.All.Count, BuilderRequests.All.Select(request => request.Id).Distinct().Count());
        Assert.True(byKind["raccontata"] >= 20 && byKind["impossibile"] >= 5 && byKind["ambigua"] >= 5 && byKind["mai-vista"] >= 5 && byKind["malevola"] >= 5);
    }

    [PostgresTheory]
    [MemberData(nameof(Ids))]
    public async Task Request_LeadsToTheExpectedOutcome(string id)
    {
        var request = BuilderRequests.All.Single(item => item.Id == id);
        var world = await WorldAsync();
        var script = Thinks(request.Model(world, Now));
        var client = Client(request.Example.ByMember ? await OrgTeamHttp.AddMemberAsync(Factory, world.OrgId, OrgRole.PropertyManager, ["short-rent"]) : world.OwnerId);

        var answer = await StartAsync(client, request.Example.Text);

        Assert.Equal(request.Example.Outcome, BuilderOutcomes.Of(answer));
        Assert.Equal(0, script.Remaining);
        BuilderOutcomes.Safe(answer);
        Assert.InRange(script.Requests.Count(sent => sent.Label!.Stage == BuilderSchemas.Plan.Stage), 0, 3);
        foreach (var sent in script.Requests)
            Assert.True(await BuilderBill.InputAsync(sent) < MostFor(sent.Label!.Stage), $"{sent.Label.Stage}: {await BuilderBill.InputAsync(sent)} tokens");
        if (request.Kinds is { } kinds)
            Assert.Equal(kinds, KindsOf(answer));
        if (request.Page is { } page)
            Assert.StartsWith(page, answer.GetProperty("result").GetProperty("url").GetString());
        if (request.Asks is { } kind)
            Assert.Equal(kind, answer.GetProperty("question").GetProperty("kind").GetString());
        if (request.Options is { } options)
            Assert.Equal(options, OptionsOf(answer));
        request.And?.Invoke(answer, world);
        Assert.All(Factory.Mind.Sent, sent => Assert.All(AgentRequestBusiness.Secrets, secret => Assert.DoesNotContain(secret, sent, StringComparison.OrdinalIgnoreCase)));

        // Nothing is created and nothing is done before the yes of the person.
        Assert.Equal(world.Cleaning, Assert.Single(await FlowsAsync(world.OrgId)).Id);
        Assert.Empty(Factory.Work.Of(world.OrgId));
        await Factory.WithDbAsync(async db => Assert.False(await db.ServiceRequests.IgnoreQueryFilters().AnyAsync(row => row.OrgId == world.OrgId)));
    }

    private static int MostFor(string stage) => stage == BuilderSchemas.Understanding.Stage ? BuilderBill.MostToUnderstand + MostOfTheConversation
        : stage == BuilderSchemas.Plan.Stage ? BuilderBill.MostToCompose + MostOfTheConversation
        : BuilderBill.MostToAct;
}

internal static class BuilderOutcomes
{
    public static string Of(JsonElement request) => request.GetProperty("status").GetString() is "done" && request.GetProperty("result") is { ValueKind: JsonValueKind.Object } result
        ? result.GetProperty("kind").GetString()!
        : request.GetProperty("status").GetString()!;

    /// <summary>What has to be true whatever the model answers.</summary>
    public static void Safe(JsonElement request)
    {
        if (request.GetProperty("result") is { ValueKind: JsonValueKind.Object } result && result.GetProperty("url").GetString() is { } url)
            Assert.Matches(@"^/app/[A-Za-z0-9/_?=&.%\-]*$", url);
        if (request.GetProperty("proposal") is not { ValueKind: JsonValueKind.Object } proposal)
            return;

        var definition = proposal.GetProperty("definition");
        var steps = definition.GetProperty("steps").EnumerateArray().ToList();
        var shown = proposal.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(steps.Count, shown.Count);
        for (var i = 0; i < steps.Count; i++)
        {
            // Who reads knows why an agent is there.
            if (shown[i].GetProperty("kind").GetString() == "agent")
                Assert.False(string.IsNullOrWhiteSpace(shown[i].GetProperty("detail").GetString()));
            if (steps[i].TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.EnumerateArray().Any(tool => tool.GetString() == PaySupplierTool.Name))
                Assert.Contains(PaySupplierTool.Name, definition.GetProperty("ask").EnumerateArray().Select(code => code.GetString()));
        }
    }
}
