using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Services.Scripts;

public class AgentScriptServiceTests
{
    private static readonly AgentScriptRequest Request = new("return 1", ["linen.order"], default, new AgentScriptLimits());

    private readonly Mock<IAgentScriptAnalyzer> _analyzer = new();
    private readonly Mock<IAgentScriptRunner> _runner = new();

    public AgentScriptServiceTests() =>
        _analyzer.Setup(analyzer => analyzer.Analyze(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>())).Returns(new AgentScriptAnalysis(true, [], []));

    [Fact]
    public async Task ExecuteAsync_AnalysisWithProblems_NeverStartsTheScript()
    {
        _analyzer.Setup(analyzer => analyzer.Analyze(Request.Code, Request.AllowedFunctions)).Returns(new AgentScriptAnalysis(false, [], ["code.syntax@1"]));

        var execution = await CreateService().ExecuteAsync(Request, (_, _) => throw new InvalidOperationException(), CancellationToken.None);

        Assert.False(execution.Result.Ok);
        Assert.Equal(AgentScriptReasons.AnalysisFailed, execution.Result.ReasonCode);
        Assert.Equal(["code.syntax@1"], execution.Analysis.Problems);
        _runner.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExecuteAsync_ScriptThatRunsAgainAfterACallDisappeared_KeepsTheKeyOfTheOthers()
    {
        var first = await ExecuteAsync(("linen.order", """{"casa":1}"""), ("linen.order", """{"casa":2}"""), ("linen.order", """{"casa":2}"""));
        var second = await ExecuteAsync(("linen.order", """{"casa":2}"""), ("linen.order", """{"casa":2}"""), ("linen.order", """{"casa":3}"""));

        Assert.Equal(3, first.Calls.Select(call => call.Call.Key).Distinct().Count());
        Assert.Equal(first.Calls[1].Call.Key, second.Calls[0].Call.Key);
        Assert.Equal(first.Calls[2].Call.Key, second.Calls[1].Call.Key);
        Assert.DoesNotContain(second.Calls[2].Call.Key, first.Calls.Select(call => call.Call.Key));
        Assert.All(first.Calls, call => Assert.InRange(call.Call.Key.Length, 1, 60));
    }

    [Fact]
    public async Task ExecuteAsync_SameInputForAnotherFunction_HasAnotherKey()
    {
        var execution = await ExecuteAsync(("linen.order", "{}"), ("supplier.request", "{}"));

        Assert.NotEqual(execution.Calls[0].Call.Key, execution.Calls[1].Call.Key);
    }

    [Fact]
    public async Task ExecuteAsync_CallThatWaitsForAPerson_IsReturnedWithItsQuestion()
    {
        var question = new AgentConfirmationRequest("amount.over_limit", 70, "EUR", new Dictionary<string, string>(), null);
        SetupRunner(new AgentScriptResult(false, AgentScriptReasons.NeedsConfirmation, null, 2, 10), ("linen.order", """{"casa":1}"""), ("linen.order", """{"casa":2}"""));

        var execution = await CreateService().ExecuteAsync(
            Request,
            (call, _) => Task.FromResult(call.Input.GetProperty("casa").GetInt32() == 1
                ? new AgentToolResult(AgentStepOutcome.Ok, "ok")
                : new AgentToolResult(AgentStepOutcome.NeedsConfirmation, "amount.over_limit", Confirmation: question)),
            CancellationToken.None);

        Assert.Same(question, execution.AwaitingConfirmation?.Result.Confirmation);
        Assert.Equal(2, execution.AwaitingConfirmation?.Call.Input.GetProperty("casa").GetInt32());
    }

    private async Task<AgentScriptExecution> ExecuteAsync(params (string Tool, string Input)[] calls)
    {
        SetupRunner(new AgentScriptResult(true, AgentScriptReasons.Ok, null, calls.Length, 10), calls);
        var execution = await CreateService().ExecuteAsync(
            Request, (_, _) => Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "ok")), CancellationToken.None);
        Assert.Null(execution.AwaitingConfirmation);
        return execution;
    }

    private void SetupRunner(AgentScriptResult result, params (string Tool, string Input)[] calls) => _runner
        .Setup(runner => runner.RunAsync(Request, It.IsAny<Func<string, JsonElement, CancellationToken, Task<AgentToolResult>>>(), It.IsAny<CancellationToken>()))
        .Returns(async (AgentScriptRequest _, Func<string, JsonElement, CancellationToken, Task<AgentToolResult>> callTool, CancellationToken ct) =>
        {
            foreach (var (tool, input) in calls)
                await callTool(tool, JsonSerializer.Deserialize<JsonElement>(input), ct);
            return result;
        });

    private AgentScriptService CreateService() => new(_analyzer.Object, _runner.Object);
}
