using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Checks;

/// <summary>The run has really written a booking: an agent that says so is not enough.</summary>
public sealed class BookingCreatedCheck(AppDbContext db) : IAgentGoalCheck
{
    public const string Name = "bookings.created";

    public string Code => Name;

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var created = await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == context.OrgId && run.SubjectType == context.Subject.Type && run.SubjectId == context.Subject.Id)
            .Where(AgentFlowRules.IsActive)
            .AnyAsync(run => db.AgentToolExecutions.Any(done => done.OrgId == context.OrgId && done.RunId == run.Id && done.Tool == BookingsCreateTool.Name && done.Outcome == AgentStepOutcome.Ok), ct);
        return created ? AgentCheckResult.Yes(NewStayCodes.Created) : AgentCheckResult.No(NewStayCodes.NothingCreated);
    }
}
