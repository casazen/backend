using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Automation;

/// <summary>The code of these flows runs in the isolated process, and reaches CasaZen through the real chain of controls.</summary>
[Collection(AutomationCollection.Name)]
public class AgentScriptStepPostgresTests(AutomationWorld world) : AutomationTestBase(world)
{
    private const string OneScript = """
        {
          "schema": 2,
          "goal": { "text": "Gli ordini sono fatti" },
          "steps": [{ "key": "conti", "kind": "script", "script": "conti" }],
          "limits": { "maxSteps": 12, "maxTokens": 0, "maxAmount": 60, "currency": "EUR" }
        }
        """;

    private const string TwoOrders = """
        const look = casazen.test.look({ day: input.now.slice(0, 10) });
        const small = casazen.test.order({ who: 'Bianchi', amount: 20 });
        const large = casazen.test.order({ who: 'Rossi', amount: 90 });
        return { free: look.free, orders: [small.order, large.order], booking: input.case.bookingId };
        """;

    private const string Reading = """
        const read = casazen.test.read({});
        return { read: read !== null };
        """;

    private static string ScriptWithTokens(int most) => OneScript.Replace("\"maxTokens\": 0", $"\"maxTokens\": {most}", StringComparison.Ordinal);

    [PostgresFact]
    public async Task Script_WhoseActionAsksTheAi_PaysItInTheRun_AndStopsAtTheLimitOfTheRun()
    {
        var workspace = await SeedAsync();
        Factory.Model.WillFinish(workspace.OrgId, tokens: 300);
        var done = await RunAsync(workspace, await StartAsync(workspace, await ScriptedFlowAsync(workspace, ScriptWithTokens(5_000), AgentAutonomy.WithinLimits, Script(Reading, ReadingTool.Name))));
        var asked = Factory.Model.Requests.Count(request => request.OrgId == workspace.OrgId);

        var stopped = await RunAsync(workspace, await StartAsync(workspace, await ScriptedFlowAsync(workspace, ScriptWithTokens(50), AgentAutonomy.WithinLimits, Script(Reading, ReadingTool.Name))));

        Assert.Equal((AgentRunStatus.Done, 300), (done.Status, done.TokensUsed));
        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.TokenLimit, 0), (stopped.Status, stopped.StatusCode, stopped.TokensUsed));
        Assert.Equal(asked, Factory.Model.Requests.Count(request => request.OrgId == workspace.OrgId));
    }

    [PostgresTheory]
    [InlineData(AgentAutonomy.WithinLimits)]
    [InlineData(AgentAutonomy.TestOnly)]
    public async Task Script_WhoseActionAsksTheAi_StopsWhenTheFlowUsedTheTokensOfTheDay(AgentAutonomy autonomy)
    {
        var workspace = await SeedAsync();
        var flowId = await ScriptedFlowAsync(workspace, ScriptWithTokens(5_000), autonomy, Script(Reading, ReadingTool.Name));
        Factory.Model.WillFinish(workspace.OrgId, tokens: 300);
        var before = await RunAsync(workspace, await StartAsync(workspace, flowId));
        await Factory.WithDbAsync(db => db.AgentRuns.IgnoreQueryFilters().Where(run => run.Id == before.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(run => run.TokensUsed, new Casazen.Core.Agents.Options.AgentEngineOptions().MaxFlowTokensPerDay)));
        var asked = Factory.Model.Requests.Count(request => request.OrgId == workspace.OrgId);

        var stopped = await RunAsync(workspace, await StartAsync(workspace, flowId));

        Assert.Equal(AgentRunStatus.Done, before.Status);
        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.FlowDayLimit), (stopped.Status, stopped.StatusCode));
        Assert.Equal(asked, Factory.Model.Requests.Count(request => request.OrgId == workspace.OrgId));

        Factory.Clock.Advance(TimeSpan.FromDays(1));
        Factory.Model.WillFinish(workspace.OrgId, tokens: 300);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, await StartAsync(workspace, flowId))).Status);
    }

    private static AgentScriptDraft Script(string code, params string[] functions) => new("conti", code, "Ordina a due fornitori.", functions.Length > 0 ? functions : ["test.look", "test.order"]);

    [PostgresFact]
    public async Task Script_ThatGoesOverTheLimit_AsksAndThenFinishesWithoutDoingAnythingTwice()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(TwoOrders)));

        var asked = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.WaitingPerson, AgentReasons.ToolAmountOverLimit), (asked.Status, asked.StatusCode));
        Assert.Equal(["Bianchi"], OrdersOf(workspace));

        Factory.Clock.Advance(TimeSpan.FromHours(30));
        Assert.Equal(AgentAnswerResult.Answered, await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve));
        var done = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.Done, done.Status);
        Assert.Equal(["Bianchi", "Rossi"], OrdersOf(workspace));
        Assert.Equal($$"""{"booking":"{{workspace.Booking.Id}}","free":true,"orders":["A1","A1"]}""", Sorted(OutputOf(done.StateJson, "conti")));
    }

    [PostgresFact]
    public async Task Script_ThatUsesTheClockAndChance_DoesNotRepeatItselfAfterTheYes()
    {
        const string code = """
            const by = new Date(Date.now() + 3600000).toISOString();
            casazen.test.order({ who: `Bianchi ${by} ${new Date().getTime()} ${Math.random()}`, amount: 20 });
            casazen.test.order({ who: 'Rossi', amount: 90 });
            return { by, now: input.now };
            """;
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(code, "test.order")));
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);
        Assert.Single(OrdersOf(workspace));

        Factory.Clock.Advance(TimeSpan.FromHours(3));
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        var done = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.Done, 2), (done.Status, OrdersOf(workspace).Count));
        var output = OutputOf(done.StateJson, "conti");
        Assert.Equal(TimeSpan.FromHours(1), output.GetProperty("by").GetDateTime() - output.GetProperty("now").GetDateTime());
    }

    [PostgresFact]
    public async Task Script_ThatAsksWithTheClock_AsksOnlyOnce()
    {
        const string code = """
            casazen.test.order({ who: 'Rossi ' + new Date().toISOString(), amount: 90 });
            return {};
            """;
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(code, "test.order")));
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);

        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);

        Assert.Equal((AgentRunStatus.Done, 1), ((await RunAsync(workspace, runId)).Status, OrdersOf(workspace).Count));
    }

    [PostgresFact]
    public async Task Script_ThatStartsAgain_KeepsWhatItHadRead()
    {
        const string code = """
            const look = casazen.test.look({});
            casazen.test.order({ who: look.free ? 'Bianchi' : 'Verdi', amount: 20 });
            casazen.test.order({ who: 'Rossi', amount: 90 });
            return { free: look.free };
            """;
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(code)));
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);

        Factory.Probe.Taken[workspace.OrgId] = true;
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        var done = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.Done, done.Status);
        Assert.Equal(["Bianchi", "Rossi"], OrdersOf(workspace));
        Assert.True(OutputOf(done.StateJson, "conti").GetProperty("free").GetBoolean());
        Assert.Single(Factory.Probe.Looks, call => call.OrgId == workspace.OrgId);
    }

    [PostgresFact]
    public async Task Script_WithANoFromThePerson_LeavesTheCaseToThem()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(TwoOrders)));
        await RunAsync(workspace, runId);

        await AnswerAsync(workspace, runId, AgentAnswerOptions.Reject);
        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.ConfirmRejected), (run.Status, run.StatusCode));
        Assert.Equal(["Bianchi"], OrdersOf(workspace));
    }

    [PostgresFact]
    public async Task Script_ThatUsesAFunctionNotAllowed_IsStoppedByTheChain()
    {
        var workspace = await SeedAsync();
        var definition = OneScript.Replace("\"script\": \"conti\"", "\"script\": \"conti\", \"onReject\": null", StringComparison.Ordinal);
        var runId = await StartAsync(workspace, await ScriptedFlowAsync(workspace, definition, AgentAutonomy.WithinLimits, Script("return casazen.test.look({ inventato: 1 });")));

        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.ToolInputInvalid), (run.Status, run.StatusCode));
        Assert.DoesNotContain(Factory.Probe.Looks, call => call.OrgId == workspace.OrgId);
    }

    [PostgresTheory]
    [InlineData("{ nothingToDo: true }", AgentStepState.Skipped)]
    [InlineData("{ nothingToDo: false }", AgentStepState.Done)]
    [InlineData("'nothingToDo'", AgentStepState.Done)]
    public async Task Script_WithNothingToDo_SkipsOnlyTheStepsThatLookAtIt(string output, AgentStepState second)
    {
        const string TwoScripts = """
            {
              "schema": 2,
              "goal": { "text": "Gli ordini sono fatti" },
              "steps": [
                { "key": "guarda", "kind": "script", "script": "guarda" },
                { "key": "conti", "kind": "script", "script": "conti", "after": ["guarda"], "when": "step.guarda.ok" }
              ],
              "limits": { "maxSteps": 12, "maxTokens": 0, "maxAmount": 60, "currency": "EUR" }
            }
            """;
        var workspace = await SeedAsync();
        var flowId = await ScriptedFlowAsync(
            workspace, TwoScripts, AgentAutonomy.WithinLimits,
            new AgentScriptDraft("guarda", $"return {output};", "Guarda se serve un ordine.", []), Script("return casazen.test.order({ who: 'Bianchi', amount: 20 });", "test.order"));

        var run = await RunAsync(workspace, await StartAsync(workspace, flowId));

        Assert.Equal((AgentRunStatus.Done, second), (run.Status, AgentJson.Read<AgentRunState>(run.StateJson)!.Of("conti").State));
        Assert.Equal(second == AgentStepState.Done ? ["Bianchi"] : [], OrdersOf(workspace));
    }

    [PostgresFact]
    public async Task Script_ChangedInTheDatabase_DoesNotRun()
    {
        var workspace = await SeedAsync();
        var flowId = await ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(TwoOrders));
        await Factory.WithDbAsync(db => db.Database.ExecuteSqlAsync(
            $"""UPDATE "AgentScripts" SET "Hash" = {new string('0', 64)} WHERE "OrgId" = {workspace.OrgId}"""));

        var run = await RunAsync(workspace, await StartAsync(workspace, flowId));

        Assert.Equal((AgentRunStatus.HandedOver, AgentScriptReasons.Altered), (run.Status, run.StatusCode));
        Assert.Empty(OrdersOf(workspace));
    }

    [PostgresFact]
    public async Task Script_WithTheFlagOff_LeavesTheCaseToThePerson()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(TwoOrders)));

        await World.WithoutAsync(FeatureFlags.AgentScripts, async () =>
        {
            var run = await RunAsync(workspace, runId);
            Assert.Equal((AgentRunStatus.HandedOver, AgentScriptReasons.Off), (run.Status, run.StatusCode));
        });
        Assert.Empty(OrdersOf(workspace));
    }

    [PostgresFact]
    public async Task Trial_OfAScript_SaysThatItWouldAskAndDoesNothing()
    {
        var workspace = await SeedAsync();
        var flowId = await ScriptedFlowAsync(workspace, OneScript, AgentAutonomy.WithinLimits, Script(TwoOrders));

        var trial = await InOrgAsync(workspace.OrgId, services =>
            services.GetRequiredService<IAgentTrialService>().TryAsync(workspace.OrgId, workspace.OwnerId, flowId, workspace.Booking.Id, CancellationToken.None));

        var tried = Assert.Single(trial.Cases);
        Assert.Equal((AgentTrialOutcome.Ask, AgentReasons.ToolAmountOverLimit), (tried.Outcome, tried.ReasonCode));
        Assert.Empty(OrdersOf(workspace));
        await Factory.WithDbAsync(async db => Assert.False(await db.AgentToolExecutions.IgnoreQueryFilters().AnyAsync(row => row.OrgId == workspace.OrgId)));
    }

    private List<string> OrdersOf(Workspace workspace) =>
        [.. Factory.Probe.Orders.Where(call => call.OrgId == workspace.OrgId).Select(call => call.Input.GetProperty("who").GetString()!)];

    private static string Sorted(JsonElement output) =>
        JsonSerializer.Serialize(new SortedDictionary<string, JsonElement>(output.EnumerateObject().ToDictionary(member => member.Name, member => member.Value), StringComparer.Ordinal));
}
