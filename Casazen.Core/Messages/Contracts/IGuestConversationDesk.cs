using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;

namespace Casazen.Core.Messages.Contracts;

/// <param name="MessageId">The last message of the guest: one answer at most is written to it.</param>
/// <param name="Unanswered">What the guest wrote since somebody last answered, oldest first. Written by a stranger: it is only something to read.</param>
/// <param name="PersonWroteAt">The last time a person of the organization wrote in this conversation.</param>
public sealed record GuestConversation(MessageThreadKey Thread, Guid MessageId, DateTime WrittenAt, IReadOnlyList<string> Unanswered, GuestConversationAnswer? Answer, DateTime? PersonWroteAt)
{
    /// <summary>A person who wrote this recently is talking with the guest, also when the last word is the guest's.</summary>
    public static readonly TimeSpan PersonHolds = TimeSpan.FromHours(12);

    public string AnswerKey => $"agent-answer-{MessageId:N}";

    public bool IsHeldByPerson(DateTime nowUtc) => PersonWroteAt is { } at && nowUtc - at < PersonHolds;
}

public sealed record GuestConversationAnswer(MessageOrigin Origin, DateTime At, string? Key, string Text);

public enum GuestAnswerOutcome
{
    Sent,

    /// <summary>Somebody else had already answered that message.</summary>
    AlreadyAnswered,

    /// <summary>The channel did not say whether it took the message.</summary>
    Unconfirmed,
    Refused,
}

/// <summary>
/// Who answers a guest. One at a time: a person before an agent, an agent before a routine and the automatic answers of the assistant. An answer of an agent carries the message it
/// answers, so that two of them never write to the same one.
/// </summary>
public interface IGuestConversationDesk
{
    /// <summary>The conversation where the guest of a stay wrote last, or <c>null</c> when no guest wrote in one that can be answered from here.</summary>
    Task<GuestConversation?> ReadAsync(HostScope scope, Guid bookingId, CancellationToken ct);

    /// <summary>An active automation answers what the guests of this house write.</summary>
    Task<bool> IsFollowedByAgentAsync(Guid orgId, Guid propertyId, Guid? bookingId, CancellationToken ct);

    Task<GuestAnswerOutcome> AnswerAsync(HostScope scope, GuestConversation conversation, string text, CancellationToken ct);
}
