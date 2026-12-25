using System.Text.RegularExpressions;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Whether the last thing the person said leaves the choice to CasaZen. What spends or writes still asks for its yes: only the questions to understand stop.</summary>
internal static partial class BuilderDelegation
{
    public static bool IsGivenBy(AgentRequestState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var said = state.Messages.Where(message => message.From == AgentRequestMessage.You).ToList();
        return said.Count > 1 && YouDecide().IsMatch(said[^1].Text);
    }

    [GeneratedRegex(
        @"\A\W*(?:decidi tu|scegli tu|fai tu|fa['’]? tu|vedi tu|come (?:vuoi|preferisci)|you (?:decide|choose)|up to you|your choice|as you (?:like|prefer))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YouDecide();
}
