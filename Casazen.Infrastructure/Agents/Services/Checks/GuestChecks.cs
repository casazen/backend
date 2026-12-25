using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Messages.Contracts;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Checks;

/// <summary>The guest is not left without an answer: somebody answered the last message, or a person is talking with them now.</summary>
public sealed class GuestAnsweredCheck(IGuestConversationDesk conversations, IAgentReachReader reaches) : IAgentGoalCheck
{
    public const string Name = "guests.answered";

    public string Code => Name;

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Subject.BookingId is not { } bookingId || await reaches.ReachAsync(context.OrgId, context.UserId, ct) is not { } reach)
            return AgentCheckResult.No(StayToolCodes.BookingNotFound);

        var evidence = StayChangeDesk.Evidence(bookingId);
        return await conversations.ReadAsync(reach.Scope, bookingId, ct) is not { Unanswered.Count: > 0 } conversation || conversation.IsHeldByPerson(context.Now)
            ? AgentCheckResult.Yes(GuestToolCodes.Answered) with { Evidence = evidence }
            : AgentCheckResult.No(GuestToolCodes.WaitsForAnswer) with { Evidence = evidence };
    }
}

/// <summary>Every section of the guide is written, or the person said in this run to leave it out.</summary>
public sealed class GuideFinishedCheck(AppDbContext db, IGuestHouseGuideWriter guides) : IAgentGoalCheck
{
    public const string Name = "guide.finished";

    public string Code => Name;

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Subject.PropertyId is not { } houseId || await guides.ReadAsync(context.OrgId, houseId, ct) is not { } guide)
            return AgentCheckResult.No("property_not_found");

        var inputs = await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == context.OrgId && run.SubjectType == context.Subject.Type && run.SubjectId == context.Subject.Id)
            .Where(AgentFlowRules.IsActive)
            .Join(
                db.AgentSteps.AsNoTracking().Where(step => (step.Tool == GuideStatusTool.Name || step.Tool == GuideSaveSectionTool.Name) && step.Outcome == AgentStepOutcome.Ok),
                run => run.Id, step => step.RunId, (_, step) => step.InputJson)
            .ToListAsync(ct);
        var skipped = inputs.SelectMany(input => AgentJson.Read<Skipped>(input)?.Skip ?? []).ToHashSet(StringComparer.Ordinal);
        var finished = GuideSections.All.All(section => !string.IsNullOrWhiteSpace(section.Read(guide)) || skipped.Contains(section.Key));
        return (finished ? AgentCheckResult.Yes(GuideToolCodes.Complete) : AgentCheckResult.No(GuideToolCodes.NotFinished)) with { Evidence = GuideSaveSectionTool.Page(houseId) };
    }

    private sealed record Skipped(IReadOnlyList<string>? Skip);
}
