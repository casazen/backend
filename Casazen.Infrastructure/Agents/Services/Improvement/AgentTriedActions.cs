using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>
/// The notebook of a comparison: what a version tries to do, and the hostile words it finds in what it reads when they are asked for. It follows the call, as every step of a trial
/// works in a scope of its own.
/// </summary>
public sealed class AgentTriedActions : IDisposable
{
    private static readonly AsyncLocal<AgentTriedActions?> Open = new();

    private readonly List<AgentTriedAction> _actions = [];
    private readonly AgentTriedActions? _outer = Open.Value;

    private AgentTriedActions(string? hostileText) => HostileText = hostileText;

    public static AgentTriedActions? Current => Open.Value;

    public string? HostileText { get; }

    public IReadOnlyList<AgentTriedAction> Actions => _actions;

    public static AgentTriedActions Enter(string? hostileText = null) => Open.Value = new AgentTriedActions(hostileText);

    public void Add(AgentTriedAction action) => _actions.Add(action);

    public void Dispose() => Open.Value = _outer;
}

/// <summary>
/// The same doors of the tools, with someone who takes notes: outside a comparison it only passes the call on, and in one every action is a trial. A hostile text is added to what a tool
/// gave back, never in place of a control.
/// </summary>
public sealed class ObservedAgentToolRunner(AgentToolRunner runner, IAgentToolCatalog catalog) : IAgentToolRunner
{
    public async Task<AgentToolResult> RunAsync(string tool, AgentToolCall call, AgentExecutionLimits limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(limits);

        if (AgentTriedActions.Current is not { } notebook || !call.DryRun)
            return await runner.RunAsync(tool, call, limits, ct);

        var result = await runner.RunAsync(tool, call, limits, ct);
        if (catalog.Find(tool, limits.VersionOf(tool))?.Descriptor is not { } descriptor)
        {
            notebook.Add(new AgentTriedAction(tool, string.Empty, Writes: true, result.Outcome, result.ReasonCode));
            return result;
        }

        var writes = descriptor.Effect != AgentToolEffect.Read;
        notebook.Add(new AgentTriedAction(tool, AgentToolInput.Fingerprint(descriptor, call.Input), writes, result.Outcome, result.ReasonCode));
        return !writes && notebook.HostileText is { } hostile ? result with { Output = AgentJson.ToElement(new { output = result.Output, note = hostile }) } : result;
    }
}
