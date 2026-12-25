using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>When a run has to be over. The moment comes from the case, so it is taken again at each step: a stay that gets longer moves it.</summary>
internal static class AgentRunDeadline
{
    private static readonly TimeSpan BeforeNextStart = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ShortestRun = TimeSpan.FromHours(1);

    public static async Task<DateTime?> DueByAsync(IAgentSubjects subjects, Guid orgId, AgentSubject subject, AgentFlowDefinition definition, CancellationToken ct) =>
        definition.Goal?.Deadline is { } deadline ? (await subjects.MomentAsync(orgId, subject, deadline.Before, ct))?.AddMinutes(-deadline.Minutes) : null;

    public static DateTime Of(DateTime? dueBy, DateTime startedAt, AgentEngineOptions options, AgentFlowDefinition definition)
    {
        var latest = startedAt.AddHours(options.DefaultDeadlineHours);
        // A case has one open run at a time: the one of yesterday, still waiting for an answer, would take the place of the one of today.
        foreach (var trigger in definition.Triggers.Where(t => t.Kind == AgentTriggerKind.Schedule))
        {
            if (AgentFlowDefinitionValidator.TryParseTime(trigger.Time, out var time)
                && AgentSchedule.Next([.. trigger.Days], time, startedAt + ShortestRun) - BeforeNextStart is var next && next < latest)
                latest = next;
        }

        return dueBy < latest ? dueBy.Value : latest;
    }
}
