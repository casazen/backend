using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Steps;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Services.Scripts;

public class ScriptCallsTests
{
    private const int MaxReadBytes = 64;

    private readonly AgentScriptMemory _memory = new() { Case = new AgentSubject("booking", Guid.NewGuid()) };
    private int _saved;

    [Fact]
    public async Task ReadAsync_WhenTheScriptStartsAgain_GivesTheFirstAnswer()
    {
        await Calls().ReadAsync("arrivi", () => Told(1));

        var again = await Calls().ReadAsync("arrivi", () => throw new InvalidOperationException("Read twice."));

        Assert.Equal((AgentStepOutcome.Ok, "1"), (again.Outcome, again.Output!.Value.GetRawText()));
    }

    [Fact]
    public async Task WriteAsync_AfterNewReads_SavesThemBeforeTheAction()
    {
        var calls = Calls();
        await calls.ReadAsync("arrivi", () => Told(1));
        var savedBefore = 0;

        await calls.WriteAsync(() => { savedBefore = _saved; return Told(2); }, CancellationToken.None);
        await calls.WriteAsync(() => Told(3), CancellationToken.None);
        await calls.ReadAsync("letti", () => Told(4));
        await calls.WriteAsync(() => Told(5), CancellationToken.None);

        Assert.Equal((1, 2, true), (savedBefore, _saved, _memory.Wrote));
    }

    [Fact]
    public async Task WriteAsync_ThatDidNothing_LeavesNoTrace()
    {
        await Calls().WriteAsync(() => Task.FromResult(new AgentToolResult(AgentStepOutcome.NeedsConfirmation, "confirm")), CancellationToken.None);

        Assert.False(_memory.Wrote);
    }

    [Fact]
    public async Task WriteAsync_AfterMoreThanItCanKeep_IsRefusedBeforeActing()
    {
        var calls = Calls();
        var tooLong = new string('a', MaxReadBytes);
        var read = await calls.ReadAsync("arrivi", () => Told(tooLong));

        var written = await calls.WriteAsync(() => throw new InvalidOperationException("Acted without being able to start again the same."), CancellationToken.None);

        Assert.Equal((AgentStepOutcome.Ok, tooLong), (read.Outcome, read.Output!.Value.GetString()));
        Assert.Equal((AgentStepOutcome.Rejected, AgentScriptReasons.ToolResultTooLarge), (written.Outcome, written.ReasonCode));
        Assert.Equal((0, 0, false), (_memory.Reads.Count, _saved, _memory.Wrote));
    }

    private ScriptCalls Calls() => new(_memory, MaxReadBytes, _ => { _saved++; return Task.CompletedTask; });

    private static Task<AgentToolResult> Told(object value) => Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "ok", JsonSerializer.SerializeToElement(value)));
}
