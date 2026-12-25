using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Outside;

/// <summary>
/// The writes asked by an assistant connected from outside. Whatever the function, nothing is done until a person accepts the request in the approval queue, reading the very
/// values that will be used; it is then done once, as the person who asked for it.
/// </summary>
public sealed class AgentOutsideRequests(
    AppDbContext db,
    IAgentToolCatalog catalog,
    IAgentToolRunner runner,
    IAgentAccess access,
    IAgentOutsideAccess outside,
    IApprovalQueueService approvals,
    AgentOutsideWords words,
    IFeatureFlags featureFlags,
    IOptions<AgentMcpOptions> options,
    TimeProvider clock,
    ILogger<AgentOutsideRequests> logger)
{
    /// <summary>Tells these requests from the conversations with the Builder, which are kept in the same place.</summary>
    public const string Intent = "outside";

    private const string TurnId = "call_1";

    public async Task<AgentOutsideAnswer> AskAsync(AgentOutsideCaller caller, AgentToolDescriptor tool, JsonElement input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(tool);

        var request = new AgentRequest { OrgId = caller.OrgId, UserId = caller.UserId, Status = AgentRequestStatus.Ready };
        var key = AgentRequestAction.KeyOf(request.Id, 1);
        var preview = await runner.RunAsync(tool.Name, CallOf(request, key, input, dryRun: true), AgentOutsideTools.LimitsFor(tool), ct);
        if (preview.Outcome is not (AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation))
            return AgentOutsideTools.AnswerOf(preview);

        var action = new AgentRequestAction(tool.Name, input, AgentToolInput.Fingerprint(tool, input), key, null, null).Asking(preview.Confirmation);
        var (kept, state) = await KeepAsync(request, action, ct);
        if (kept is null)
            return AgentOutsideTools.Refused(AgentOutsideCodes.TooManyWaiting);

        // A repeated request finds the one that waits: the queue gives back the same item for the same words.
        if (!ReferenceEquals(kept, request) && await db.ApprovalQueueItems.AnyAsync(item => item.OrgId == kept.OrgId && item.ItemType == ApprovalItemTypes.AgentAction && item.ItemId == kept.Id, ct))
            return Waiting(kept);

        var said = await words.OfAsync(kept.OrgId, kept.UserId, tool, state.Action!.Input, preview.Confirmation, ct);
        await approvals.SubmitForApprovalAsync(kept.OrgId, ApprovalItemTypes.AgentAction, kept.Id, said.Text, isAiGenerated: false, propertyId: said.PropertyId, cancellationToken: ct);
        logger.LogInformation("Request {RequestId} of a connected assistant for {Tool} waits for a person in org {OrgId}", kept.Id, tool.Name, kept.OrgId);
        return Waiting(kept);
    }

    public async Task<AgentOutsideAnswer?> FindAsync(AgentOutsideCaller caller, Guid requestId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (await FindAsync(caller.OrgId, requestId, ct) is not { } found || !string.Equals(found.Request.UserId, caller.UserId, StringComparison.Ordinal))
            return null;
        return EndOf(found.State) is { } end ? end with { RequestId = requestId } : Waiting(found.Request);
    }

    /// <summary>The yes of a person who could do the same by hand. The request stays open when it was not done, so it can be accepted again or refused.</summary>
    /// <returns><c>null</c> when the item is not one of these requests.</returns>
    public async Task<ApprovalActionResult?> AcceptAsync(ApprovalQueueItem item, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        if (await FindAsync(item.OrgId, item.ItemId, ct) is not { } found)
            return null;

        var (request, state) = found;
        if (EndOf(state) is { } end)
            return end.Status == AgentOutsideStatus.Done ? ApprovalActionResult.Executed() : ApprovalActionResult.Failed(end.Code);
        if (state.Action is not { } action)
            return ApprovalActionResult.Failed(AgentOutsideCodes.NotFound);
        if (!featureFlags.IsOn(FeatureFlags.AgentMcp) || catalog.Find(action.Tool)?.Descriptor is not { } tool)
            return ApprovalActionResult.Failed(AgentReasons.ToolDisabled);
        if (!await outside.IsAllowedAsync(item.OrgId, ct))
            return ApprovalActionResult.Failed(AgentOutsideCodes.OrgOff);
        if (item.EditedContentText is not null)
            return ApprovalActionResult.Failed(AgentOutsideCodes.NotEditable);
        if (await RefusalForAsync(item, request, action, tool, userId, ct) is { } refusal)
            return ApprovalActionResult.Failed(refusal);

        // Written before anything is done: the runner looks for the yes here, and a second attempt after an answer that was lost finds the same key.
        await SaveAsync(request, state with { Action = action with { ApprovedAt = Now } }, ct);
        var result = await runner.RunAsync(tool.Name, CallOf(request, action.Key, action.Input, dryRun: false), AgentOutsideTools.LimitsFor(tool), ct);
        switch (result.Outcome)
        {
            case AgentStepOutcome.Ok:
                await EndAsync(request, state, action.Tool, AgentOutsideTools.AnswerOf(result), CancellationToken.None);
                return ApprovalActionResult.Executed();

            case AgentStepOutcome.Failed:
                return ApprovalActionResult.Failed(result.ReasonCode);

            case AgentStepOutcome.NeedsConfirmation:
                var said = await words.OfAsync(request.OrgId, request.UserId, tool, action.Input, result.Confirmation, CancellationToken.None);
                await SaveAsync(request, AskedAgain(state, action, tool, result.Confirmation), CancellationToken.None);
                item.ContentText = said.Text;
                return ApprovalActionResult.Failed(AgentOutsideCodes.Changed);

            default:
                // Refused with nothing done. The refusal belongs to this key: with a new one the person can try again once the reason is gone.
                var number = state.Actions + 1;
                await SaveAsync(request, state with { Actions = number, Action = action with { Key = AgentRequestAction.KeyOf(request.Id, number), ApprovedAt = null } }, CancellationToken.None);
                return ApprovalActionResult.Failed(result.ReasonCode);
        }
    }

    /// <summary>Which of these approval items, all of the agents, were asked by a connected assistant. The others are the questions of a flow.</summary>
    public async Task<IReadOnlySet<Guid>> AmongAsync(Guid orgId, IReadOnlyCollection<Guid> itemIds, CancellationToken ct) =>
        await db.AgentRequests.AsNoTracking().Where(request => request.OrgId == orgId && itemIds.Contains(request.Id)).Select(request => request.Id).ToHashSetAsync(ct);

    /// <returns><c>false</c> when the item is not one of these requests.</returns>
    public async Task<bool> RefuseAsync(ApprovalQueueItem item, bool expired, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (await FindAsync(item.OrgId, item.ItemId, ct) is not { } found)
            return false;

        if (found.State.Action is { } action)
        {
            // Accepted once with an answer that never came back: a no cannot say that nothing was done.
            var end = action.ApprovedAt is not null ? new AgentOutsideAnswer(AgentOutsideStatus.Failed, AgentOutsideCodes.Unsure)
                : expired ? new AgentOutsideAnswer(AgentOutsideStatus.Expired, AgentOutsideCodes.Expired)
                : AgentOutsideTools.Refused(AgentOutsideCodes.SaidNo);
            await EndAsync(found.Request, found.State, action.Tool, end, ct);
        }

        return true;
    }

    private static AgentRequestState AskedAgain(AgentRequestState state, AgentRequestAction action, AgentToolDescriptor tool, AgentConfirmationRequest? asked) => state with
    {
        Action = action.Asking(asked) with { InputHash = AgentToolInput.Fingerprint(tool, action.Input) },
    };

    // Tried with no effect as the person who says yes: their own houses, permissions and modules decide whether that yes is worth something.
    private async Task<string?> RefusalForAsync(ApprovalQueueItem item, AgentRequest request, AgentRequestAction action, AgentToolDescriptor tool, string userId, CancellationToken ct)
    {
        if (!await access.CanAsync(item.OrgId, userId, HostPermissions.AgentsWrite, item.PropertyId, ct))
            return AgentReasons.ToolForbidden;
        if (string.Equals(userId, request.UserId, StringComparison.Ordinal))
            return null;

        var look = await runner.RunAsync(tool.Name, CallOf(request, action.Key, action.Input, dryRun: true) with { UserId = userId }, AgentOutsideTools.LimitsFor(tool), ct);
        return look.ReasonCode is AgentReasons.ToolForbidden or AgentReasons.ToolOutOfScope ? look.ReasonCode : null;
    }

    // One at a time for each person: two equal calls arriving together leave one request, and the most that can wait is respected.
    private async Task<(AgentRequest? Request, AgentRequestState State)> KeepAsync(AgentRequest request, AgentRequestAction action, CancellationToken ct)
    {
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.AgentOutsideRequests, $"{request.OrgId:N}:{request.UserId}"));
        var now = Now;
        var waiting = (await db.AgentRequests.AsNoTracking()
                .Where(other => other.OrgId == request.OrgId && other.UserId == request.UserId && other.Status == AgentRequestStatus.Ready && other.ExpiresAt > now)
                .ToListAsync(ct))
            .Select(other => (Request: other, State: AgentRequestState.FromStored(other.StateJson)))
            .Where(other => IsOutside(other.State) && other.State.Action is not null)
            .ToList();
        if (waiting.FirstOrDefault(other => other.State.Action!.Tool == action.Tool && other.State.Action.InputHash == action.InputHash) is { Request: { } same, State: var known })
            return (same, known);
        if (waiting.Count >= options.Value.MaxWaiting)
            return (null, new AgentRequestState());

        var state = new AgentRequestState { Place = new AgentRequestPlace(Intent), Action = action, Actions = 1 };
        (request.StateJson, request.CreatedAt, request.UpdatedAt, request.ExpiresAt) = (state.ToJson(), now, now, now.AddDays(options.Value.RequestDays));
        db.AgentRequests.Add(request);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        db.Entry(request).State = EntityState.Detached;
        return (request, state);
    }

    private async Task<(AgentRequest Request, AgentRequestState State)?> FindAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        var request = await db.AgentRequests.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == orgId && row.Id == id, ct);
        return request is not null && AgentRequestState.FromStored(request.StateJson) is var state && IsOutside(state) ? (request, state) : null;
    }

    // What was asked is not needed any more: only how it ended stays.
    private Task EndAsync(AgentRequest request, AgentRequestState state, string tool, AgentOutsideAnswer end, CancellationToken ct) =>
        SaveAsync(request, state with { Action = null, Turns = [new AgentTurn(TurnId, tool, AgentJson.Empty, AgentJson.ToElement(end))] }, ct);

    // Written straight to the row: the queue saves its own item on the same context.
    private Task SaveAsync(AgentRequest request, AgentRequestState state, CancellationToken ct)
    {
        var json = state.ToJson();
        var now = Now;
        return db.AgentRequests.Where(row => row.OrgId == request.OrgId && row.Id == request.Id)
            .ExecuteUpdateAsync(row => row.SetProperty(item => item.StateJson, json).SetProperty(item => item.UpdatedAt, now), ct);
    }

    private static bool IsOutside(AgentRequestState state) => state.Place.Intent == Intent;

    private static AgentOutsideAnswer? EndOf(AgentRequestState state) => state.Turns is [{ Result: var result }, ..] ? AgentJson.Read<AgentOutsideAnswer>(result.GetRawText()) : null;

    private static AgentOutsideAnswer Waiting(AgentRequest request) =>
        new(AgentOutsideStatus.Waiting, AgentOutsideCodes.Waiting, RequestId: request.Id, ExpiresAt: request.CreatedAt.AddDays(ApprovalQueueRules.ExpirationDays));

    private static AgentToolCall CallOf(AgentRequest request, string key, JsonElement input, bool dryRun) =>
        new(request.OrgId, request.UserId, null, key, input, dryRun) { AskedNow = true };

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}
