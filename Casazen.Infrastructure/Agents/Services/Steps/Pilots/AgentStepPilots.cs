using Casazen.Core.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Infrastructure.Agents.Services.Steps.Pilots.AgentPilotMove;

namespace Casazen.Infrastructure.Agents.Services.Steps.Pilots;

/// <summary>
/// Asked before the AI at every turn of a step. A pilot makes the readings a case always begins with, so that the AI finds them done, and in the steps of the ready flows it does the whole
/// work when the rules leave nothing to judge. <c>null</c> means that somebody has to understand something: the AI goes on from there.
/// </summary>
internal static class AgentStepPilots
{
    private static readonly Func<AgentPilotCase, AgentPilotMove?>[] All = [CleaningPilot.NextOf, StayPilot.NextOf, GuidePilot.NextOf, CompliancePilot.NextOf, ReadsTheHouses];

    public static AgentPilotMove? NextOf(AgentPilotCase given) => All.Select(pilot => pilot(given)).FirstOrDefault(move => move is not null);

    // Prices, rules of the calendar and new bookings are asked by the name of a house and written by its identifier.
    private static AgentPilotMove? ReadsTheHouses(AgentPilotCase given) =>
        given is { Last: null, PropertyId: null } && given.Has(PropertiesListTool.Name)
        && (given.Knows(AgentSkillNames.Prices) || given.Knows(AgentSkillNames.Revenue) || (given.Knows(AgentStaySkillNames.NewStay) && given.Has(BookingsCreateTool.Name)))
            ? Do(PropertiesListTool.Name, new { })
            : null;
}
