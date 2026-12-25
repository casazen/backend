namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// The houses the tool being run may touch, for the tools that list or search: the ones the flow names and its owner reaches. The runner fills it before
/// <see cref="IAgentTool.ExecuteAsync"/>; <c>null</c> means every house of the organization.
/// </summary>
public interface IAgentToolScope
{
    IReadOnlyList<Guid>? PropertyIds { get; }
}

/// <summary>A tool that belongs to a commercial module besides the AI one, which every flow needs.</summary>
public interface IAgentToolModule
{
    string Module { get; }
}
