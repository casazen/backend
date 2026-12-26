using System.Net;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>What the Builder learns of an organization from its requests, with no AI: the corrections, the answers, the drafts nobody wanted and how the flows did.</summary>
public class BuilderLearningPostgresTests(BuilderSkillFactory factory) : AgentBuilderTestBase(factory), IClassFixture<BuilderSkillFactory>
{
    private const string Linen = "Ogni venerdì ordina la biancheria";
    private const string First = "yours_1";
    private const string Hour = "A che ora preparo l'ordine della biancheria?";
    private const string Solutions = "/api/agents/memory?scope=solutions";
    private const string Unwanted = "did not want a flow";

    private static object Wants(string? house = null, object? question = null) => Understood(
        "automation", Linen, names: house is null ? null : [("house", house)], starts: ["schedule"], functions: ["bookings.arrivals"], question: question);

    private static object Plan(string time = "8:00", string[]? houses = null) => Flow(
        "Biancheria del venerdì", "Ogni venerdì prepara l'ordine e, dopo il tuo sì, lo manda.",
        [
            Script("conta", "Conta i letti da preparare.", CountBeds, ["bookings.arrivals"]),
            Confirm("si", "Mando l'ordine?", ["conta"], "step.conta.ok"),
            Webhook("ordine", BuilderWorld.Shop, ["si"], when: "step.si.ok", input: ["conta"]),
        ],
        [At(time, 5)], houses: houses);

    private async Task<Guid> SwitchedOnAsync(HttpClient client, JsonElement draft)
    {
        var done = await ConfirmAsync(client, await ConfirmAsync(client, draft, "create"), "create", "withinLimits");
        Assert.Equal("done", StatusOf(done));
        return done.GetProperty("result").GetProperty("flowId").GetGuid();
    }

    private async Task<Guid> LinenOnAsync(HttpClient client)
    {
        Thinks(Wants("Casa Trastevere"), Plan(houses: ["house_1"]));
        return await SwitchedOnAsync(client, await StartAsync(client, $"{Linen} per Casa Trastevere"));
    }

    private async Task RefuseAsync(HttpClient client)
    {
        Thinks(Wants(), Plan());
        Assert.Equal("done", StatusOf(await ConfirmAsync(client, await StartAsync(client, Linen), "cancel")));
    }

    /// <summary>What the model is told when it writes the next draft for the same work.</summary>
    private async Task<string> ToldToWriteAsync(HttpClient client)
    {
        var script = Thinks(Wants(), Plan());
        await StartAsync(client, "Ogni venerdì conta gli arrivi e prepara l'ordine degli asciugamani");
        return script.Requests[1].System;
    }

    private async Task<string> ToldToUnderstandAsync(HttpClient client)
    {
        var script = Thinks(Understood("page", "Vedere le prenotazioni", page: Page("bookings")));
        await StartAsync(client, $"{Linen} per Casa Navigli");
        return Assert.Single(script.Requests).System;
    }

    private async Task<JsonElement> AskedAsync(HttpClient client, object question)
    {
        Thinks(Wants(question: question), Wants(), Plan());
        var asked = await StartAsync(client, Linen);
        Assert.Equal("asking", StatusOf(asked));
        return asked;
    }

    private async Task<List<AgentBuilderSignal>> SignalsAsync(Guid orgId)
    {
        List<AgentBuilderSignal> rows = [];
        await Factory.WithDbAsync(async db => rows = await db.AgentBuilderSignals.IgnoreQueryFilters().AsNoTracking().Where(row => row.OrgId == orgId).OrderBy(row => row.CreatedAt).ToListAsync());
        return rows;
    }

    private async Task<List<JsonElement>> MemoriesAsync(HttpClient client) => [.. (await ReadAsync(await client.GetAsync(Solutions))).EnumerateArray()];

    private async Task RetainAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentLearningRetentionJob>().ExecuteAsync(CancellationToken.None);
    }

    private Task RanAsync(BuilderWorld world, Guid flowId, AgentRunStatus status, int times, int minutes, string? code = null, bool dryRun = false) => Factory.WithDbAsync(async db =>
    {
        var version = await db.AgentFlowVersions.IgnoreQueryFilters().FirstAsync(row => row.FlowId == flowId);
        for (var i = 0; i < times; i++)
        {
            db.AgentRuns.Add(new AgentRun
            {
                OrgId = world.OrgId,
                FlowId = flowId,
                FlowVersionId = version.Id,
                FlowVersionNumber = version.Number,
                SubjectType = "property",
                SubjectId = world.Trastevere.Id,
                TriggerKey = $"prova:{Guid.NewGuid():N}",
                OwnerUserId = world.OwnerId,
                Status = status,
                StatusCode = code,
                DryRun = dryRun,
                StartedAt = Now.AddMinutes(minutes),
                EndedAt = Now.AddMinutes(minutes + 1),
                Deadline = Now.AddDays(1),
            });
        }

        await db.SaveChangesAsync();
    });

    [PostgresFact]
    public async Task Correction_MadeOnce_IsToldTheNextTimeAndOnlyToThatOrganization()
    {
        var world = await WorldAsync();
        var other = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks(Wants(), Plan(), Wants(), Plan("9:30"));
        await SwitchedOnAsync(client, await AnswerAsync(client, await StartAsync(client, Linen), "Spostalo alle 9:30"));

        Assert.Contains("moved the time to 09:30", await ToldToWriteAsync(client));
        Assert.DoesNotContain("moved the time", await ToldToWriteAsync(Client(other.OwnerId)));
    }

    [PostgresFact]
    public async Task Answer_GivenOnce_IsTheFirstChoiceTheNextTimeAndIsStillAsked()
    {
        var world = await WorldAsync();
        var other = await WorldAsync();
        var client = Client(world.OwnerId);
        await AnswerAsync(client, await AskedAsync(client, Ask(Hour)), "Alle 9:30");

        var again = await AskedAsync(client, Ask(Hour));

        Assert.Equal(["Alle 9:30"], OptionsOf(again));
        Assert.Empty(OptionsOf(await AskedAsync(Client(other.OwnerId), Ask(Hour))));

        // The last answer takes the place of the one before.
        Thinks(Wants(), Plan("10:00"));
        await AnswerAsync(client, again, "Alle 10");
        Assert.Equal("Alle 10", Assert.Single(await SignalsAsync(world.OrgId)).Answer);
    }

    [PostgresFact]
    public async Task Answer_AHouse_IsKeptWithoutItsNameAndComesFirst()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var asked = await AskedAsync(client, Ask("Per quale casa?", "house"));
        await AnswerAsync(client, asked, world.Trastevere.Id.ToString("D"));

        var row = Assert.Single(await SignalsAsync(world.OrgId));
        Assert.Equal((world.Trastevere.Id, null), (row.SubjectId!.Value, row.Answer));
        var again = OptionsOf(await AskedAsync(client, Ask("Per quale casa?", "house")));
        Assert.Equal(world.Trastevere.Name, again[0]);
        Assert.Equal(2, again.Length);
    }

    [PostgresTheory]
    [InlineData("Chiara Fontana, tel. 333 1234567")]
    [InlineData("scrivi a chiara@example.com")]
    [InlineData("Come per Casa Trastevere")]
    [InlineData("come a trastevere")]
    [InlineData("Decidi tu")]
    public async Task Answer_WithSomebodyOrNothingInIt_IsNotLearned(string answer)
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);

        await AnswerAsync(client, await AskedAsync(client, Ask(Hour)), answer);

        Assert.Empty(await SignalsAsync(world.OrgId));
    }

    [PostgresFact]
    public async Task Draft_Refused_IsLoweredFromTheSecondTimeUntilSomebodyWantsItAgain()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);

        await RefuseAsync(client);
        Assert.DoesNotContain(Unwanted, await ToldToWriteAsync(client));
        await RefuseAsync(client);
        Assert.Contains(Unwanted, await ToldToWriteAsync(client));

        await LinenOnAsync(client);
        Assert.Empty(await SignalsAsync(world.OrgId));
        Assert.DoesNotContain(Unwanted, await ToldToWriteAsync(client));
    }

    [PostgresFact]
    public async Task Draft_LeftUntilItExpires_CountsAsRefused()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        for (var i = 0; i < 2; i++)
        {
            Thinks(Wants(), Plan());
            await StartAsync(client, Linen);
        }

        await Factory.WithDbAsync(db => db.AgentRequests.IgnoreQueryFilters().Where(row => row.OrgId == world.OrgId).ExecuteUpdateAsync(set => set.SetProperty(row => row.ExpiresAt, Now.AddDays(-1))));
        await RetainAsync();

        Assert.Equal(2, (await SignalsAsync(world.OrgId)).Count(row => row.Kind == AgentBuilderSignalKind.Refused));
        Assert.Contains(Unwanted, await ToldToWriteAsync(client));
    }

    [PostgresFact]
    public async Task Trust_FallsWithOneFailureAndComesBackAfterFiveGoodCases()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var flowId = await LinenOnAsync(client);
        Assert.Contains(First, await ToldToUnderstandAsync(client));

        await RanAsync(world, flowId, AgentRunStatus.Failed, 1, 0, dryRun: true);
        await RanAsync(world, flowId, AgentRunStatus.Failed, 1, 1, Core.Agents.AgentRunResults.ProviderErrorCodes.First());
        Assert.Contains(First, await ToldToUnderstandAsync(client));

        await RanAsync(world, flowId, AgentRunStatus.Failed, 1, 10, "step_failed");
        Assert.DoesNotContain(First, await ToldToUnderstandAsync(client));

        await RanAsync(world, flowId, AgentRunStatus.Done, 4, 20);
        Assert.DoesNotContain(First, await ToldToUnderstandAsync(client));
        await RanAsync(world, flowId, AgentRunStatus.Done, 1, 30);
        Assert.Contains(First, await ToldToUnderstandAsync(client));
    }

    [PostgresFact]
    public async Task Flow_Stopped_IsNotProposedTheSameAlsoAfterItIsGone()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        var flowId = await LinenOnAsync(client);

        await InOrgAsync(world.OrgId, services => services.GetRequiredService<IAgentFlowService>().DeleteAsync(world.OrgId, world.OwnerId, flowId, CancellationToken.None));

        Assert.Contains(Unwanted, await ToldToWriteAsync(client));
        await RetainAsync();
        Assert.Equal(AgentBuilderSignalKind.Stopped, Assert.Single(await SignalsAsync(world.OrgId)).Kind);
        Assert.Contains(Unwanted, await ToldToWriteAsync(client));
    }

    [PostgresFact]
    public async Task Memory_ListsWhatWasLearnedAndDeletingItMakesTheBuilderForget()
    {
        var world = await WorldAsync();
        var other = await WorldAsync();
        var client = Client(world.OwnerId);
        var stranger = Client(other.OwnerId);
        await AnswerAsync(client, await AskedAsync(client, Ask(Hour)), "Alle 9:30");
        await RefuseAsync(client);
        await RefuseAsync(client);
        var answer = Assert.Single(await MemoriesAsync(client), row => row.GetRawText().Contains("9:30", StringComparison.Ordinal));
        Assert.Equal(2, (await MemoriesAsync(client)).Count);
        Assert.Empty(await MemoriesAsync(stranger));

        var id = answer.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"/api/agents/memory/{id}")).StatusCode);
        foreach (var row in await MemoriesAsync(client))
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/agents/memory/{row.GetProperty("id").GetGuid()}")).StatusCode);

        Assert.Empty(await SignalsAsync(world.OrgId));
        Assert.Empty(OptionsOf(await AskedAsync(client, Ask(Hour))));
        Assert.DoesNotContain(Unwanted, await ToldToWriteAsync(client));
    }

    [PostgresFact]
    public async Task Memory_OfACorrection_IsReadInBothLanguagesAndDeleted()
    {
        var world = await WorldAsync();
        var client = Client(world.OwnerId);
        Thinks(Wants(), Plan(), Wants(), Plan("9:30"));
        await SwitchedOnAsync(client, await AnswerAsync(client, await StartAsync(client, Linen), "Spostalo alle 9:30"));

        var row = Assert.Single(await MemoriesAsync(client));
        Assert.Contains("09:30", row.GetRawText());
        Assert.DoesNotContain("time_moved", row.GetRawText());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/agents/memory/{row.GetProperty("id").GetGuid()}")).StatusCode);

        Assert.DoesNotContain("moved the time", await ToldToWriteAsync(client));
    }

    [PostgresFact]
    public async Task Answer_GoesAwayAfterAYearOrWithTheGuestItSpeaksOf_AndForgetsWhoGaveIt()
    {
        var world = await WorldAsync();
        var spoken = Row($"Per {BuilderWorld.GuestFirstName} {BuilderWorld.GuestLastName}?", Now);
        await Factory.WithDbAsync(async db =>
        {
            db.AgentBuilderSignals.AddRange(spoken, Row("Vecchia?", Now.AddDays(-AgentBuilderSignal.RetentionDays - 1)), Row("Recente?", Now));
            await db.SaveChangesAsync();
        });

        await RetainAsync();
        Assert.Equal(["Per", "Recente?"], (await SignalsAsync(world.OrgId)).Select(row => row.Question!.Split(' ')[0]).Order());

        await Factory.WithDbAsync(async db =>
        {
            await AgentGuestDataEraser.EraseAsync(db, await db.Guests.IgnoreQueryFilters().SingleAsync(guest => guest.Id == world.Booking.GuestId), Now, CancellationToken.None);
            await db.SaveChangesAsync();
        });
        await InOrgAsync(world.OrgId, async services =>
        {
            await services.GetRequiredService<IAgentMemberDataEraser>().EraseAsync(world.OrgId, Guid.NewGuid(), world.OwnerId, CancellationToken.None);
            await services.GetRequiredService<Casazen.Infrastructure.Data.AppDbContext>().SaveChangesAsync();
        });
        var left = Assert.Single(await SignalsAsync(world.OrgId));
        Assert.Equal(("Recente?", null), (left.Question, left.UserId));

        AgentBuilderSignal Row(string question, DateTime at) => new()
        {
            OrgId = world.OrgId,
            Kind = AgentBuilderSignalKind.Answer,
            UserId = world.OwnerId,
            Topic = "Words",
            Functions = "bookings.arrivals",
            Question = question,
            Answer = "Sì",
            CreatedAt = at,
        };
    }
}
