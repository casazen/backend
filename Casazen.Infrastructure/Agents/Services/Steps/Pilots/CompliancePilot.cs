using System.Text.Json;
using Casazen.Core.Agents.Services;
using static Casazen.Infrastructure.Agents.Services.Steps.Pilots.AgentPilotMove;

namespace Casazen.Infrastructure.Agents.Services.Steps.Pilots;

/// <summary>The evening of the receipts: the rules already wrote each problem in the words of the person, with what to do about it. Putting them in order needs no AI.</summary>
internal static class CompliancePilot
{
    private const int MostProblems = 3;
    private const int MostCharacters = 500;

    public static AgentPilotMove? NextOf(AgentPilotCase given)
    {
        if (given is not { RulesAreEnough: true, Language: { } language } || !given.Knows(AgentSkillNames.Compliance) || !given.Before.TryGetValue(ReceiptsAndSubmissions.MatchStep, out var found))
            return null;

        var problems = ((JsonElement?)found).RowsAt("problems").Select(row => row.TextAt("text")).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (problems.Count == 0)
            return null;

        // Whole problems only: half a sentence about an obligation is worse than none.
        var told = problems.Take(MostProblems).ToList();
        while (told.Count > 1 && told.Sum(problem => problem.Length + 1) > MostCharacters)
            told.RemoveAt(told.Count - 1);
        if (told.Count < problems.Count)
            told.Add(AgentPilotTexts.Get("ComplianceMore", language));
        return Done(string.Join('\n', told));
    }
}
