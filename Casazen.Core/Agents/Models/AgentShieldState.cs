using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Models;

/// <summary>
/// The placeholders a step already gave, with what they stand for. It holds real names: it lives only in the memory of the step, which is stored encrypted with its run, so that
/// after a wait or a restart the same person keeps the same placeholder.
/// </summary>
public sealed record AgentShieldState(
    IReadOnlyList<AgentShieldPerson> People,
    IReadOnlyDictionary<string, string> Originals,
    IReadOnlyDictionary<string, string> Placeholders);

/// <summary><paramref name="Name"/> is <c>null</c> for a word that several people share: it belongs to none of them.</summary>
public sealed record AgentShieldPerson(string Key, string Label, int Forms, AgentPersonKind Kind, string? Name, bool OfTheCase);
