using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class ScriptedAgentModelTests
{
    private static readonly AgentToolDescriptor Find = new(
        "cleaning.find_window", 1, AgentToolEffect.Read, "agents.read", null,
        """{"type":"object","properties":{"bookingId":{"type":"string"}},"required":["bookingId"],"additionalProperties":false}""", AgentConfirmation.Never, "Finds a window.");

    [Fact]
    public async Task DecideAsync_FollowsTheScriptAndKeepsTheRequests()
    {
        var model = new ScriptedAgentModel().Calls("cleaning.find_window", new { bookingId = "b1" }).Says("Fatto").RunsOutOfCredit().IsUnavailable(AgentModelReasons.NotConfigured);

        var first = await model.DecideAsync(Request(), CancellationToken.None);
        var second = await model.DecideAsync(Request(), CancellationToken.None);
        var third = await model.DecideAsync(Request(), CancellationToken.None);
        var fourth = await model.DecideAsync(Request(), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.ToolCall, "cleaning.find_window", "b1"), (first.Kind, first.ToolName, first.Arguments!.Value.GetProperty("bookingId").GetString()));
        Assert.Equal((AgentModelReplyKind.Text, "Fatto"), (second.Kind, second.Text));
        Assert.Equal(AgentModelReplyKind.OutOfCredit, third.Kind);
        Assert.Equal((AgentModelReplyKind.Unavailable, false), (fourth.Kind, fourth.ProviderConfigured));
        Assert.Equal((4, 0), (model.Requests.Count, model.Remaining));
    }

    [Fact]
    public async Task DecideAsync_ScriptTheRealModelCouldNotFollow_Raises()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScriptedAgentModel().DecideAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScriptedAgentModel().Calls("supplier.pay").DecideAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScriptedAgentModel().Calls("cleaning.find_window").DecideAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScriptedAgentModel().Answers(new { ok = true }).DecideAsync(Request(), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ScriptedAgentModel().Says("x").DecideAsync(Request() with { Purpose = "other" }, CancellationToken.None));
    }

    [Fact]
    public async Task Answers_ReturnsAnObjectValidForTheSchema()
    {
        var model = new ScriptedAgentModel().Answers(new { ok = true });

        var reply = await model.DecideAsync(Request() with { ResponseSchema = """{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"]}""" }, CancellationToken.None);

        Assert.Equal(AgentModelReplyKind.Structured, reply.Kind);
        Assert.True(reply.Arguments!.Value.GetProperty("ok").GetBoolean());
    }

    private static AgentModelRequest Request() =>
        new(Guid.NewGuid(), "System", [new AgentModelMessage(AgentModelRole.User, "Vai")], [Find], null, AiModelTier.Economy, 500, AgentTokenPurposes.Agents);
}
