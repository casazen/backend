using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Brings the request to who may change the flow. They read it as the words of a colleague and decide: nothing of it is understood, or done, in their name before that.</summary>
public sealed class BuilderOwners(AppDbContext db, AgentBell bell, IOptions<AgentBuilderOptions> options, TimeProvider clock)
{
    internal async Task<BuilderTurn> AskAsync(AgentRequest request, AgentRequestState state, AgentFlowView flow, string text, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var name = await db.Users.AsNoTracking().Where(user => user.Id == request.UserId).Select(user => (user.FirstName + " " + user.LastName).Trim()).FirstOrDefaultAsync(ct);
        var who = string.IsNullOrWhiteSpace(name) ? AgentBuilderTexts.Of("Colleague") : name;
        var asked = new AgentRequestState
        {
            Messages = [new AgentRequestMessage(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("ColleagueAsks", who, flow.Flow.Name, text))],
            Place = new AgentRequestPlace(AgentRequestIntents.Edit, FlowId: flow.Flow.Id),
            Question = new AgentRequestQuestion(AgentBuilderTexts.Of("ColleagueQuestion"), AgentRequestQuestionKind.Choice, AgentRequestQuestionPurpose.AskedByColleague)
            {
                Options = [new AgentRequestOption(BuilderKeys.Yes, AgentBuilderTexts.Of("ColleagueYes")), new AgentRequestOption(BuilderKeys.No, AgentBuilderTexts.Of("ColleagueNo"))],
            },
        };
        var theirs = new AgentRequest
        {
            OrgId = request.OrgId,
            UserId = flow.Flow.OwnerUserId,
            Text = text,
            StateJson = asked.ToJson(),
            Status = AgentRequestStatus.Asking,
            FlowId = flow.Flow.Id,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now.AddDays(options.Value.RequestDays),
        };
        db.AgentRequests.Add(theirs);
        await bell.AddChangeRequestedAsync(theirs, ct);
        await db.SaveChangesAsync(ct);

        var owner = flow.People.GetValueOrDefault(flow.Flow.OwnerUserId) ?? AgentBuilderTexts.Of("Colleague");
        return BuilderTurn.Finish(state.Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("OwnerAsked", owner)), new AgentRequestResult(AgentRequestResultKind.Action, AgentBuilderTexts.Of("ResultOwnerAsked")));
    }
}
