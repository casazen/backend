using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Exceptions;
using Casazen.Core.Search;
using Casazen.Infrastructure.Agents.Services.Builtins;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// The door of the Builder: whose request it is, whether it is still open, one answer at a time. The conversation is written, encrypted, at every step: whoever closes the page
/// finds it where it was.
/// </summary>
public sealed class AgentRequestService(
    AppDbContext db,
    IAgentFlowService flows,
    IAgentReachReader reaches,
    BuilderConversation conversation,
    BuilderDirectory directory,
    BuilderFiles files,
    BuilderLaunch launch,
    BuilderOwners owners,
    BuilderRoutines routines,
    BuilderSignals signals,
    IOptions<AgentBuilderOptions> options,
    TimeProvider clock) : IAgentRequestService
{
    private static readonly HashSet<string> YesWords = new(StringComparer.Ordinal) { "si", "yes", "ok" };

    public async Task<AgentRequestView> StartAsync(Guid orgId, string userId, AgentRequestInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var text = TextOrThrow(input.Text);
        var reach = await reaches.ReachAsync(orgId, userId, ct) ?? throw AgentErrors.NoAccess();
        var flow = await PlaceOrThrowAsync(orgId, userId, input.Place, reach, ct);
        var place = input.Place;
        if (place.Intent == AgentRequestIntents.AskAuthor && flow is null or { CanEdit: true })
            place = place with { Intent = flow is null ? null : AgentRequestIntents.Edit };

        var now = Now;
        var state = AgentRequestState.StartingFrom(text) with { Place = place };
        var request = new AgentRequest
        {
            OrgId = orgId,
            UserId = userId,
            Text = text,
            StateJson = state.ToJson(),
            Status = AgentRequestStatus.Asking,
            FlowId = place.FlowId,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now.AddDays(options.Value.RequestDays),
        };
        db.AgentRequests.Add(request);
        await db.SaveChangesAsync(ct);
        db.Entry(request).State = EntityState.Detached;

        return await InTurnAsync(request, async (_, current) =>
            place.Intent == AgentRequestIntents.AskAuthor ? await owners.AskAsync(request, current, flow!, text, ct) : await conversation.GoOnAsync(request, current, ct), ct);
    }

    public async Task<AgentRequestView> GetAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var request = await OpenedAsync(orgId, userId, id, ct);
        var state = AgentRequestState.FromStored(request.StateJson);
        if (request.Status == AgentRequestStatus.Testing && IsLost(request))
            return await InTurnAsync(request, (_, current) => Task.FromResult(new BuilderTurn(current, AgentRequestStatus.Proposal)), ct);

        // A request born from a suggestion, or whose first answer was cut off, has only the words of the person: this is the moment it is understood.
        return request.Status == AgentRequestStatus.Asking && state.Question is null
            ? await InTurnAsync(request, (_, current) => conversation.GoOnAsync(request, current, ct), ct, orElse: new AgentRequestView(request, state))
            : new AgentRequestView(request, state);
    }

    public async Task<AgentRequestView> AnswerAsync(Guid orgId, string userId, Guid id, string answer, string? questionId, CancellationToken ct)
    {
        var text = TextOrThrow(answer);
        return await InTurnAsync(EnsureOpen(await FindAsync(orgId, userId, id, ct)), (request, state) =>
        {
            EnsureSameQuestion(state, questionId);
            return state.Question is { } question ? AnsweredAsync(request, state, question, text, ct) : WrittenAsync(request, state, text, ct);
        }, ct);
    }

    public async Task<AgentRequestView> AttachAsync(Guid orgId, string userId, Guid id, AgentRequestUpload file, string? questionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        return await InTurnAsync(EnsureOpen(await FindAsync(orgId, userId, id, ct)), async (request, state) =>
        {
            EnsureSameQuestion(state, questionId);
            var said = state.Said(AgentRequestMessage.You, AgentBuilderTexts.Of("FileSent", BuilderPlanReader.Cut(file.FileName, 120) ?? "file"));
            return await files.ReadAsync(orgId, file, ct) is { } read
                ? await GoOnAsync(request, said with { Files = [.. state.Files.Where(other => other.Name != read.Name), read] }, ct)
                : BuilderTurn.AskAgain(said.Form is null ? said.Reopened() : said, AgentBuilderTexts.Of("FileUnreadable"));
        }, ct);
    }

    public async Task<AgentRequestView> ConfirmAsync(Guid orgId, string userId, Guid id, AgentRequestChoice choice, AgentAutonomy? autonomy, CancellationToken ct)
    {
        var opened = await FindAsync(orgId, userId, id, ct);
        if (HasEndedWith(opened, choice))
            return ViewOf(opened);
        if (choice == AgentRequestChoice.Cancel)
        {
            return opened.Status == AgentRequestStatus.Done
                ? ViewOf(opened)
                : await InTurnAsync(opened, async (request, state) =>
                {
                    await DiscardAsync(request, state, ct);
                    await signals.RefusedAsync(request, state, ct);
                    return EndedBy(choice, BuilderTurn.Finish(state.Reopened(), null));
                }, ct, repeated: choice);
        }

        return await InTurnAsync(EnsureOpen(opened), async (request, state) =>
        {
            if (state.Proposal is not { } proposal || request.Status is not (AgentRequestStatus.Proposal or AgentRequestStatus.Match or AgentRequestStatus.Testing or AgentRequestStatus.Ready))
            {
                return choice == AgentRequestChoice.Separate && request.Status == AgentRequestStatus.Match
                    ? await conversation.SeparateAsync(request, state.Reopened(), ct)
                    : throw NotReady();
            }

            if (choice == AgentRequestChoice.Separate && proposal.FlowId is not null)
            {
                await DiscardAsync(request, state, ct);
                return await conversation.SeparateAsync(request, state.Reopened(), ct);
            }

            var turn = request.Status == AgentRequestStatus.Ready ? await SwitchOnAsync(request, state, autonomy, ct) : await TryAsync(request, state, ct);
            if (turn.Status == AgentRequestStatus.NotPossible)
                await DiscardAsync(request, state, ct);
            return EndedBy(choice, turn);
        }, ct, repeated: choice);
    }

    private static BuilderTurn EndedBy(AgentRequestChoice choice, BuilderTurn turn) =>
        turn.Status == AgentRequestStatus.Done ? turn with { State = turn.State with { EndedBy = choice } } : turn;

    // The answer to a choice can get lost on the way: who sends it again wants to know how it ended, and not that it is too late.
    private bool HasEndedWith(AgentRequest request, AgentRequestChoice choice) =>
        request.Status == AgentRequestStatus.Done && request.ExpiresAt > Now && AgentRequestState.FromStored(request.StateJson).EndedBy == choice;

    private static AgentRequestView ViewOf(AgentRequest request) => new(request, AgentRequestState.FromStored(request.StateJson));

    private async Task<BuilderTurn> TryAsync(AgentRequest request, AgentRequestState state, CancellationToken ct)
    {
        var before = request.Status == AgentRequestStatus.Testing ? AgentRequestStatus.Proposal : request.Status;
        Task KeepAsync(AgentRequestState prepared) => SaveAsync(request, new BuilderTurn(prepared, AgentRequestStatus.Testing), ct);

        await KeepAsync(state);
        try
        {
            return await launch.TryAsync(request, state, KeepAsync, ct);
        }
        catch
        {
            // What was prepared stays with the draft: the next trial uses it again instead of making it twice.
            await SaveAsync(request, new BuilderTurn(AgentRequestState.FromStored(request.StateJson), before), CancellationToken.None);
            throw;
        }
    }

    private async Task<BuilderTurn> SwitchOnAsync(AgentRequest request, AgentRequestState state, AgentAutonomy? autonomy, CancellationToken ct)
    {
        try
        {
            return await launch.SwitchOnAsync(request, state, autonomy, ct);
        }
        catch (DomainConflictException ex) when (ex.Code == "flow_version_conflict")
        {
            // Somebody changed the flow while this draft was being looked at: it is written again on what is there now, and tried again.
            await DiscardAsync(request, state, ct);
            return await conversation.AgainAsync(request, (state.Reopened() with { Proposal = null }).Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("FlowChangedMeanwhile")), state.Proposal?.FlowId, ct);
        }
    }

    private async Task<BuilderTurn> AnsweredAsync(AgentRequest request, AgentRequestState state, AgentRequestQuestion question, string answer, CancellationToken ct)
    {
        var chosen = question.Options.FirstOrDefault(option => string.Equals(option.Key, answer, StringComparison.OrdinalIgnoreCase) || Same(option.Label, answer));
        var said = state.Said(AgentRequestMessage.You, chosen?.Label ?? answer);
        switch (question.Purpose)
        {
            // Whatever the person writes, how the write they approved ended comes first: the same key finds it out and does nothing twice.
            case AgentRequestQuestionPurpose.Retry when state.Action is { ApprovedAt: not null }:
                return await conversation.CarryOutAsync(request, state with { Question = null }, ct);

            case AgentRequestQuestionPurpose.Retry when chosen is not null:
                return await GoOnAsync(request, state, ct);

            case AgentRequestQuestionPurpose.Data when state.Form?.Need is not null:
                return await conversation.FillInAsync(request, state, chosen?.Key ?? answer, chosen?.Label, ct);

            case AgentRequestQuestionPurpose.Confirm when chosen?.Key == BuilderKeys.Yes || YesWords.Contains(SearchText.Fold(answer)):
                // Written before anything is done: the runner looks for the yes in the database, and who comes back after a call that was cut off finds how to go on.
                var approved = said with { Action = state.Action! with { ApprovedAt = Now } };
                await SaveAsync(request, BuilderConversation.AskToRetry(approved), ct);
                return await conversation.CarryOutAsync(request, approved with { Question = null }, ct);

            case AgentRequestQuestionPurpose.Confirm when chosen?.Key == BuilderKeys.No:
                return BuilderTurn.Finish(said.Reopened().Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("ActionNotDone")), new AgentRequestResult(AgentRequestResultKind.Action, AgentBuilderTexts.Of("ResultNothing")));

            case AgentRequestQuestionPurpose.Conflict when chosen?.Key == BuilderKeys.Keep && state.Match is { } kept:
                return BuilderTurn.Finish(
                    said.Reopened().Said(AgentRequestMessage.Casazen, AgentBuilderTexts.Of("NothingChanges")),
                    new AgentRequestResult(AgentRequestResultKind.Flow, AgentBuilderTexts.Of("ResultFlowStays", kept.Name), kept.FlowId));

            case AgentRequestQuestionPurpose.Conflict when chosen?.Key == BuilderKeys.New && state is { Match: { } old, Proposal: { } proposal }:
                return new BuilderTurn(said.Reopened().Said(AgentRequestMessage.Casazen, proposal.Words) with { Proposal = proposal with { PausesFlowId = old.FlowId, PausesFlowName = old.Name } }, AgentRequestStatus.Proposal);

            case AgentRequestQuestionPurpose.Memory when chosen?.Key.Split(':') is [var type, var id] && Guid.TryParse(id, out var subject) && question.Memory is { } sentence:
                return await conversation.RememberChosenAsync(request, said.Reopened(), sentence, new AgentMemorySubjectView(type, subject, chosen.Label), ct);

            case AgentRequestQuestionPurpose.AskedByColleague when chosen?.Key == BuilderKeys.Yes:
                return await conversation.GoOnAsync(request, state.Reopened().Said(AgentRequestMessage.You, request.Text), ct);

            case AgentRequestQuestionPurpose.AskedByColleague when chosen?.Key == BuilderKeys.No:
                return BuilderTurn.Finish(said.Reopened(), new AgentRequestResult(AgentRequestResultKind.Action, AgentBuilderTexts.Of("ResultNothing")));
        }

        if (question.About is { } about)
        {
            var (named, words) = await conversation.ChooseAsync(request, state, about, chosen?.Key ?? answer, ct);
            said = named.Said(AgentRequestMessage.You, words);
        }

        await conversation.LearnAsync(request, said, question, chosen?.Label ?? answer, ct);
        return await GoOnAsync(request, said, ct);
    }

    // While a function is being given its values the job is known: only the words that are not about it start from what the person wants.
    private Task<BuilderTurn> GoOnAsync(AgentRequest request, AgentRequestState state, CancellationToken ct) =>
        state.Form is null ? conversation.GoOnAsync(request, state.Reopened(), ct) : conversation.ResumeAsync(request, state, ct);

    // Words written while a draft, a match or a «not possible» is open: the conversation starts again from there, with the draft at hand.
    private async Task<BuilderTurn> WrittenAsync(AgentRequest request, AgentRequestState state, string text, CancellationToken ct)
    {
        if (state.Gap is { OwnersFlowId: { } flowId, Alternative: { } ask } && Same(ask, text))
            return await owners.AskAsync(request, state.Reopened().Said(AgentRequestMessage.You, text), await flows.GetAsync(request.OrgId, request.UserId, flowId, ct), request.Text, ct);

        await DiscardAsync(request, state, ct);
        return await conversation.GoOnAsync(request, (state with { Proposal = state.Proposal is { } draft ? BuilderRoutines.Unprepared(draft) : null }).Reopened().Said(AgentRequestMessage.You, text), ct);
    }

    private async Task DiscardAsync(AgentRequest request, AgentRequestState state, CancellationToken ct)
    {
        if (state.Proposal is { Routines.Count: > 0 } && await reaches.ReachAsync(request.OrgId, request.UserId, ct) is { } reach)
            await routines.DiscardAsync(request.OrgId, reach, state.Proposal, ct);
    }

    /// <summary>One turn at a time, on the conversation as it is now. A double click finds the door closed and does nothing twice.</summary>
    private async Task<AgentRequestView> InTurnAsync(
        AgentRequest request, Func<AgentRequest, AgentRequestState, Task<BuilderTurn>> work, CancellationToken ct, AgentRequestView? orElse = null, AgentRequestChoice? repeated = null)
    {
        await using var turn = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db, PostgresAdvisoryLocks.Scope.AgentRequest, request.Id.ToString("N"), ct);
        if (turn is null)
            return orElse ?? throw new DomainConflictException("agent_request_busy", "AgentRequestBusy");

        var current = await FindAsync(request.OrgId, request.UserId, request.Id, ct);
        if (current.UpdatedAt != request.UpdatedAt || current.Status != request.Status)
        {
            if (orElse is not null || (repeated is { } choice && HasEndedWith(current, choice)))
                return ViewOf(current);

            // A second click read what the first one was about to change: without this, two clicks on «Prova» would try the flow and switch it on.
            EnsureOpen(current);
            throw new DomainConflictException("agent_request_busy", "AgentRequestBusy");
        }

        await SaveAsync(current, await work(current, AgentRequestState.FromStored(current.StateJson)), ct);
        return ViewOf(current);
    }

    // Written straight to the row: the services called in the meantime share this context and may have cleared or saved it.
    private async Task SaveAsync(AgentRequest request, BuilderTurn turn, CancellationToken ct)
    {
        var now = Now;
        request.StateJson = turn.State.ToJson();
        request.Status = turn.Status;
        request.FlowId = turn.State.Result?.FlowId ?? turn.State.Proposal?.FlowId ?? turn.State.Match?.FlowId ?? turn.State.Place.FlowId;
        request.UpdatedAt = now;
        request.ExpiresAt = now.AddDays(options.Value.RequestDays);
        await db.AgentRequests.Where(row => row.OrgId == request.OrgId && row.Id == request.Id).ExecuteUpdateAsync(
            row => row
                .SetProperty(item => item.StateJson, request.StateJson)
                .SetProperty(item => item.Status, request.Status)
                .SetProperty(item => item.FlowId, request.FlowId)
                .SetProperty(item => item.UpdatedAt, request.UpdatedAt)
                .SetProperty(item => item.ExpiresAt, request.ExpiresAt),
            ct);
    }

    private async Task<AgentRequest> FindAsync(Guid orgId, string userId, Guid id, CancellationToken ct) =>
        await db.AgentRequests.AsNoTracking().FirstOrDefaultAsync(request => request.Id == id && request.OrgId == orgId && request.UserId == userId, ct)
        ?? throw new NotFoundException("The request was not found") { Code = "agent_request_not_found", MessageKey = "AgentRequestNotFound" };

    private async Task<AgentRequest> OpenedAsync(Guid orgId, string userId, Guid id, CancellationToken ct)
    {
        var request = await FindAsync(orgId, userId, id, ct);
        return request.ExpiresAt > Now ? request : throw new DomainGoneException("agent_request_expired", "AgentRequestExpired");
    }

    private AgentRequest EnsureOpen(AgentRequest request)
    {
        if (request.ExpiresAt <= Now)
            throw new DomainGoneException("agent_request_expired", "AgentRequestExpired");
        if (request.Status == AgentRequestStatus.Done)
            throw new DomainConflictException("agent_request_closed", "AgentRequestClosed");
        if (request.Status == AgentRequestStatus.Testing && !IsLost(request))
            throw new DomainConflictException("agent_request_busy", "AgentRequestBusy");
        return request;
    }

    // An answer sent twice, or from a page left open, would be taken for the answer to the next question. With no question open the person writes freely, and there is nothing to name.
    private static void EnsureSameQuestion(AgentRequestState state, string? questionId)
    {
        if (!string.Equals(state.Question?.Id, questionId, StringComparison.Ordinal))
            throw new DomainConflictException("agent_request_question_changed", "AgentRequestQuestionChanged");
    }

    private bool IsLost(AgentRequest request) => request.UpdatedAt.AddMinutes(options.Value.TrialMinutes) < Now;

    private async Task<AgentFlowView?> PlaceOrThrowAsync(Guid orgId, string userId, AgentRequestPlace place, AgentReach reach, CancellationToken ct)
    {
        if (place.PropertyId is { } house && (!reach.Reaches(house) || !await db.Properties.AnyAsync(property => property.OrgId == orgId && property.Id == house && !property.IsDeleted, ct)))
            throw PlaceNotFound();
        if (place.BookingId is { } booking && await directory.BookingAsync(orgId, reach, booking, ct) is null)
            throw PlaceNotFound();
        if (place.FlowId is not { } flowId)
            return null;

        var flow = await flows.GetAsync(orgId, userId, flowId, ct);
        return flow.Flow.BuiltinKey is null ? flow : throw AgentBuiltins.ReadOnly();
    }

    private string TextOrThrow(string? text)
    {
        if (text?.Trim() is not { Length: > 0 } clean)
            throw new DomainRuleException("agent_request_text_required", "AgentRequestTextRequired");
        return clean.Length <= options.Value.MaxTextLength ? clean : throw new DomainRuleException("agent_request_text_too_long", "AgentRequestTextTooLong", options.Value.MaxTextLength);
    }

    private static NotFoundException PlaceNotFound() => new("The place of the request was not found or is not within reach") { Code = "agent_request_place_not_found", MessageKey = "AgentRequestPlaceNotFound" };

    private static DomainConflictException NotReady() => new("agent_request_not_ready", "AgentRequestNotReady");

    private static bool Same(string left, string right) => SearchText.Fold(left) == SearchText.Fold(right);

    // In whole microseconds, as the database keeps it: the same instant is compared before and after it is saved.
    private DateTime Now
    {
        get
        {
            var now = clock.GetUtcNow().UtcDateTime;
            return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        }
    }
}
