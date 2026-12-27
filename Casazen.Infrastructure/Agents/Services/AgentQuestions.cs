using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentQuestions(
    AppDbContext db,
    IAgentAccess access,
    IAgentToolCatalog catalog,
    IAgentTextRenderer texts,
    IAgentRunStarter starter,
    IAgentRealtimePublisher realtime,
    AgentBell bell,
    IApprovalQueueService approvals,
    IInternalActivityService activities,
    TimeProvider clock,
    ILogger<AgentQuestions> logger) : IAgentQuestions
{
    public const int MaxTextAnswerLength = 1_000;

    private static readonly CultureInfo QueueLanguage = CultureInfo.GetCultureInfo("it");

    public async Task PublishAsync(Guid orgId, Guid waitId, CancellationToken ct)
    {
        if (await FindAsync(orgId, waitId, ct) is not { } found || found.Wait.ResolvedAt is not null || AgentJson.Read<AgentQuestion>(found.Wait.QuestionJson) is not { } question)
            return;

        var (wait, run) = found;
        if (wait is { Kind: AgentWaitKind.Confirmation, ApprovalItemId: null })
        {
            var text = texts.Question(question, QueueLanguage);
            var item = await approvals.SubmitForApprovalAsync(
                orgId,
                ApprovalItemTypes.AgentAction,
                wait.Id,
                text.Detail is null ? text.Title : $"{text.Title}\n\n{text.Detail}",
                isAiGenerated: false,
                propertyId: run.PropertyId,
                situationCode: wait.Code.Length <= ApprovalQueueItem.SituationCodeMaxLength ? wait.Code : null,
                cancellationToken: ct);
            wait.ApprovalItemId = item.Id;
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Answered or closed in the meantime: the queue must not keep asking.
                db.Entry(wait).State = EntityState.Detached;
                await CloseItemAsync(item, null, null, null, ct);
                return;
            }
        }
        else if (wait.Kind != AgentWaitKind.Confirmation)
        {
            await bell.RingAsync(run, AgentNotificationTypes.Question, $"agent-wait:{wait.Id:N}", ct);
        }

        await realtime.QuestionAsync(orgId, run.Id, run.PropertyId, question, ct);
    }

    public async Task<AgentAnswerResult> AnswerAsync(Guid orgId, Guid waitId, string userId, string option, JsonElement? value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        if (await FindAsync(orgId, waitId, ct) is not { } found || AgentJson.Read<AgentQuestion>(found.Wait.QuestionJson) is not { } question)
            return AgentAnswerResult.NotFound;

        var (wait, run) = found;
        if (!await MayAnswerAsync(wait, run, (permission, propertyId) => access.CanAsync(orgId, userId, permission, propertyId, ct)))
            return AgentAnswerResult.NotAllowed;
        if (wait.ResolvedAt is not null || !run.IsActive)
            return AgentAnswerResult.AlreadyAnswered;
        if (question.Options.All(known => known.Key != option) || !TryReadValue(question, option, value, out var answer, out var amount))
            return AgentAnswerResult.InvalidOption;

        // The person answers for the amount they wrote, not for the one that was proposed.
        if (amount is not null)
            wait.Amount = amount;
        wait.ResolvedByUserId = userId;
        run.WithPerson = true;
        return await ResolveAsync(wait, run, option, answer, ct) ? AgentAnswerResult.Answered : AgentAnswerResult.AlreadyAnswered;
    }

    public async Task<bool> WakeAsync(Guid orgId, Guid waitId, string option, JsonElement? value, CancellationToken ct)
    {
        if (await FindAsync(orgId, waitId, ct) is not { } found || found.Wait.ResolvedAt is not null || !found.Run.IsActive)
            return false;

        if (!await ResolveAsync(found.Wait, found.Run, option, value, ct))
            return false;

        await WithdrawAsync(orgId, waitId, null, ct);
        return true;
    }

    public async Task WithdrawAsync(Guid orgId, Guid waitId, string? reason, CancellationToken ct)
    {
        var item = await db.ApprovalQueueItems
            .FirstOrDefaultAsync(i => i.OrgId == orgId && i.ItemType == ApprovalItemTypes.AgentAction && i.ItemId == waitId && i.Status == ApprovalStatus.Pending, ct);
        if (item is null)
            return;

        var wait = await db.AgentWaits.AsNoTracking().FirstOrDefaultAsync(w => w.OrgId == orgId && w.Id == waitId, ct);
        await CloseItemAsync(item, wait?.ResolvedByUserId, wait?.Option, reason, ct);
    }

    private async Task<(AgentWait Wait, AgentRun Run)?> FindAsync(Guid orgId, Guid waitId, CancellationToken ct)
    {
        var wait = await db.AgentWaits.FirstOrDefaultAsync(w => w.OrgId == orgId && w.Id == waitId, ct);
        var run = wait is null ? null : await db.AgentRuns.FirstOrDefaultAsync(r => r.OrgId == orgId && r.Id == wait.RunId, ct);
        return run is null ? null : (wait!, run);
    }

    public async Task<IReadOnlySet<Guid>> AnswerableAsync(Guid orgId, string userId, IReadOnlyCollection<(AgentWait Wait, AgentRun Run)> asked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(asked);

        // A long list asks for the same few permissions on the same few houses: each is read once.
        var read = new Dictionary<(string Permission, Guid? PropertyId), bool>();
        async Task<bool> CanAsync(string permission, Guid? propertyId)
        {
            if (!read.TryGetValue((permission, propertyId), out var can))
                read[(permission, propertyId)] = can = await access.CanAsync(orgId, userId, permission, propertyId, ct);
            return can;
        }

        var answerable = new HashSet<Guid>();
        foreach (var (wait, run) in asked)
        {
            if (await MayAnswerAsync(wait, run, CanAsync))
                answerable.Add(wait.Id);
        }

        return answerable;
    }

    // Whoever may do it by hand may say yes to it: the yes of a person without that permission would be a way round it.
    private async Task<bool> MayAnswerAsync(AgentWait wait, AgentRun run, Func<string, Guid?, Task<bool>> canAsync) =>
        await canAsync(HostPermissions.AgentsWrite, run.PropertyId)
        && (wait.Tool is null || catalog.Find(wait.Tool) is not { } tool || await canAsync(tool.Descriptor.Permission, run.PropertyId));

    private async Task<bool> ResolveAsync(AgentWait wait, AgentRun run, string option, JsonElement? value, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        wait.ResolvedAt = now;
        wait.Option = option;
        wait.ResolutionCode = option;
        wait.ValueJson = value is { } given ? AgentJson.Serialize(given) : null;
        run.Status = AgentRunStatus.Running;
        run.StatusCode = null;
        run.NextStepAt = now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(wait).State = EntityState.Detached;
            db.Entry(run).State = EntityState.Detached;
            return false;
        }

        logger.LogInformation("Wait {WaitId} of agent run {RunId} in org {OrgId} ended with {Option}", wait.Id, run.Id, run.OrgId, option);
        await starter.ScheduleAsync(run.OrgId, run.Id, ct);
        await realtime.RunChangedAsync(run.OrgId, run.Id, run.FlowId, run.PropertyId, run.Status, ct);
        return true;
    }

    private async Task CloseItemAsync(ApprovalQueueItem item, string? userId, string? option, string? reason, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (userId is not null)
        {
            var approved = option != AgentAnswerOptions.Reject;
            item.Status = approved ? ApprovalStatus.Approved : ApprovalStatus.Rejected;
            item.ApprovedByUserId = userId;
            item.ApprovedAt = now;
            if (approved)
            {
                item.OriginActionStatus = ApprovalOriginActionStatus.Executed;
                item.OriginActionExecutedAt = now;
                item.OriginActionError = null;
            }
            else
            {
                item.RejectionReason = reason;
            }
        }
        else
        {
            item.Status = ApprovalStatus.Expired;
        }

        await db.SaveChangesAsync(ct);
        if (item.ActivityId is not { } activityId)
            return;

        try
        {
            await activities.CloseAsync(activityId, userId ?? InternalActivity.ClosedBySystem, ct);
        }
        catch (NotFoundException)
        {
            logger.LogInformation("The To do of approval item {ItemId} was not there any more: nothing to close", item.Id);
        }
    }

    private static bool TryReadValue(AgentQuestion question, string option, JsonElement? value, out JsonElement? answer, out decimal? amount)
    {
        answer = null;
        amount = null;
        if (question.Input is not { } input || option == AgentAnswerOptions.Reject || value is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } given)
            return question.Input is not { Kind: AgentQuestionInput.TextKind } || option == AgentAnswerOptions.Reject;

        switch (input.Kind)
        {
            case AgentQuestionInput.AmountKind when given.ValueKind == JsonValueKind.Number && given.TryGetDecimal(out var number)
                                                                                           && number is > 0 and <= AgentOrgSettings.HighestMaxAmount:
                amount = decimal.Round(number, 2, MidpointRounding.ToZero);
                answer = AgentJson.ToElement(amount.Value);
                return true;
            case AgentQuestionInput.TextKind when given.ValueKind == JsonValueKind.String && given.GetString()?.Trim() is { Length: > 0 and <= MaxTextAnswerLength } text:
                answer = AgentJson.ToElement(text);
                return true;
            default:
                return false;
        }
    }
}
