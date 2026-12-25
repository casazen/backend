using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Messages.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Messages.Services;

public sealed class GuestConversationDesk(AppDbContext db, IMessageReplyService messages, IFeatureFlags featureFlags) : IGuestConversationDesk
{
    public const string MessageReceived = "guestMessageReceived";

    private const int MostRead = 40;
    private const int MostUnanswered = 10;

    public async Task<GuestConversation?> ReadAsync(HostScope scope, Guid bookingId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        if (!await db.Bookings.AsNoTracking().Where(booking => booking.OrgId == scope.OrgId && booking.Id == bookingId).InScope(scope).AnyAsync(ct))
            return null;

        var written = new List<GuestConversation>();
        if (await DirectAsync(scope.OrgId, bookingId, ct) is { } direct)
            written.Add(direct);
        written.AddRange(await FromChannelsAsync(scope.OrgId, bookingId, ct));
        return written.MaxBy(conversation => conversation.WrittenAt);
    }

    public async Task<bool> IsFollowedByAgentAsync(Guid orgId, Guid propertyId, Guid? bookingId, CancellationToken ct)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.AgentEngine))
            return false;

        var listening = await db.AgentFlows.AsNoTracking()
            .Where(flow => flow.OrgId == orgId && flow.Status == AgentFlowStatus.Active && flow.DeletedAt == null && flow.Autonomy != AgentAutonomy.TestOnly
                           && db.AgentTriggers.Any(trigger => trigger.OrgId == orgId && trigger.FlowId == flow.Id && trigger.Kind == AgentTriggerKind.Event
                                                              && trigger.EventType == MessageReceived && trigger.RevokedAt == null))
            .Join(db.AgentFlowVersions.AsNoTracking(), flow => new { FlowId = flow.Id, Number = flow.ActiveVersion }, version => new { version.FlowId, version.Number },
                (flow, version) => new { flow.PropertyIds, version.DefinitionJson })
            .ToListAsync(ct);
        if (listening.Any(flow => (flow.PropertyIds is not { Length: > 0 } houses || houses.Contains(propertyId)) && Answers(flow.DefinitionJson)))
            return true;
        if (bookingId is not { } stay)
            return false;

        var working = await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == orgId && run.BookingId == stay && !run.DryRun)
            .Where(AgentFlowRules.IsActive)
            .Join(db.AgentFlowVersions.AsNoTracking(), run => run.FlowVersionId, version => version.Id, (_, version) => version.DefinitionJson)
            .ToListAsync(ct);
        return working.Any(Answers);
    }

    public async Task<GuestAnswerOutcome> AnswerAsync(HostScope scope, GuestConversation conversation, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(conversation);

        var result = await messages.ReplyAsync(scope, conversation.Thread, text, conversation.AnswerKey, userId: null, MessageOrigin.Assistant, ruleCode: null, ct);
        if (result.Replayed && !string.Equals(result.Message?.Text, GuestMessageRules.NormalizeText(text), StringComparison.Ordinal))
            return GuestAnswerOutcome.AlreadyAnswered;

        return result.State switch
        {
            OtaMessageDeliveryState.Error => GuestAnswerOutcome.Refused,
            OtaMessageDeliveryState.ManualVerify => GuestAnswerOutcome.Unconfirmed,
            _ => GuestAnswerOutcome.Sent,
        };
    }

    private static bool Answers(string definitionJson) =>
        AgentJson.Read<AgentFlowDefinition>(definitionJson)?.Steps.Any(step => step.Tools.Contains(GuestReplyTool.Name, StringComparer.Ordinal)) == true;

    private async Task<GuestConversation?> DirectAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var lines = await db.GuestMessages.AsNoTracking()
            .Where(message => message.OrgId == orgId && message.Thread.BookingId == bookingId)
            .OrderByDescending(message => message.CreatedAt)
            .Take(MostRead)
            .Select(message => new Line(message.Id, message.Sender == GuestMessageSender.Guest, message.Origin, message.CreatedAt, message.Text, message.IdempotencyKey))
            .ToListAsync(ct);
        return Of(MessageThreadKey.ForDirect(bookingId), lines);
    }

    private async Task<IReadOnlyList<GuestConversation>> FromChannelsAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var threads = await db.OtaMessageThreads.AsNoTracking()
            .Where(thread => thread.OrgId == orgId && thread.BookingId == bookingId && thread.AnonymizedAt == null)
            .Select(thread => thread.Id)
            .ToListAsync(ct);
        var found = new List<GuestConversation>();
        foreach (var thread in threads)
        {
            var lines = await db.OtaMessages.AsNoTracking()
                .Where(message => message.OrgId == orgId && message.ThreadId == thread && message.DeliveryState != OtaMessageDeliveryState.Error)
                .OrderByDescending(message => message.SentAt)
                .Take(MostRead)
                .Select(message => new Line(message.Id, message.Direction == OtaMessageDirection.Inbound, message.Origin, message.SentAt, message.Text, message.IdempotencyKey))
                .ToListAsync(ct);
            if (Of(MessageThreadKey.ForOta(thread), lines) is { } conversation)
                found.Add(conversation);
        }

        return found;
    }

    // A message a routine sends at its hour (how to enter, what to pay) answers nobody.
    private static GuestConversation? Of(MessageThreadKey key, List<Line> newestFirst)
    {
        if (newestFirst.Find(line => line.FromGuest) is not { } last)
            return null;

        var answer = newestFirst.Find(line => !line.FromGuest && line.Origin != MessageOrigin.Automation && line.At >= last.At);
        var unanswered = answer is not null
            ? []
            : newestFirst.TakeWhile(line => line.FromGuest || line.Origin == MessageOrigin.Automation).Where(line => line.FromGuest).Take(MostUnanswered).Reverse().Select(line => line.Text).ToList();
        return new GuestConversation(
            key, last.Id, last.At, unanswered,
            answer is null ? null : new GuestConversationAnswer(answer.Origin, answer.At, answer.Key, answer.Text),
            newestFirst.Find(line => !line.FromGuest && line.Origin == MessageOrigin.Person)?.At);
    }

    private sealed record Line(Guid Id, bool FromGuest, MessageOrigin Origin, DateTime At, string Text, string? Key);
}
