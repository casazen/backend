using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;

namespace Casazen.Tests.Integration.Agents.Automation;

/// <summary>An action that asks the AI to read a text by itself, as the one that reads the message of a guest does.</summary>
public sealed class ReadingTool(IUntrustedReader reader) : IAgentTool
{
    public const string Name = "test.read";

    private const string Wanted = """{"type":"object","properties":{"hour":{"type":"integer"}},"additionalProperties":false}""";

    public AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "property.read", null, """{"type":"object","additionalProperties":false}""", AgentConfirmation.Never, "Reads what a guest wrote.");

    public async Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct) =>
        await reader.ReadAsync(call.OrgId, "Arrivo alle nove di sera.", Wanted, AgentTokenPurposes.Agents, ct) is { } read
            ? new AgentToolResult(AgentStepOutcome.Ok, "step.done", read)
            : new AgentToolResult(AgentStepOutcome.Rejected, "test.unreadable");
}
