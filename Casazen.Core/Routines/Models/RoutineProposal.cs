using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Routines.Services;

namespace Casazen.Core.Routines.Models;

public enum RoutineProposalOutcome
{
    Proposal,
    Question,
    Impossible,

    /// <summary>The host asks what could be automated: the answer is what keeps coming back in the to-do list.</summary>
    Recurring,

    /// <summary>The model answered something CasaZen cannot run: nothing of it is shown, the host is asked to say it again.</summary>
    Unclear,
}

public enum RoutineRefusalReason
{
    SupplierPayment,
    Fiscal,
    Identity,
    DataDeletion,
    Prices,
    Schedule,
    Promotional,
    Other,
}

public enum RecurringWorkAutomation
{
    Cleaning,
    Replies,
    Alloggiati,
    GuestDocuments,
    OwnerDocuments,
}

public sealed record RoutineConversationTurn(bool FromHost, string Text);

public sealed record ProposedMessage(string Body, string Language);

public sealed record ProposedAction(
    RoutineActionType Type, string? Text = null, int? DueInDays = null, int? Days = null, int? Hours = null, string? Tag = null, ProposedMessage? Message = null,
    StayChangeLimits? StayChange = null);

public sealed record ProposedConditions(
    Guid? PropertyId = null, string? PropertyName = null, IReadOnlyList<BookingSource>? Channels = null,
    int? MinNights = null, int? MaxNights = null, int? MinGuests = null, int? MaxGuests = null);

/// <param name="NotCovered">What the host asked for and these steps do not do, in the host's language: always shown.</param>
/// <param name="CheckInLinkDays">Set when the message carries the online check-in link and may leave too early for it: how many days the link lasts.</param>
public sealed record ProposedRoutine(
    string Name, string Summary, RoutineEventType Event, int? Days, int? Hours, ProposedConditions Conditions,
    IReadOnlyList<ProposedAction> Actions, string? NotCovered = null, int? CheckInLinkDays = null);

public sealed record RecurringWork(string ActivityType, int Count, RecurringWorkAutomation? Automation);

public sealed record RoutineProposal(
    RoutineProposalOutcome Outcome, string? Message = null, RoutineRefusalReason? Reason = null, IReadOnlyList<string>? Options = null,
    ProposedRoutine? Routine = null, IReadOnlyList<RecurringWork>? Recurring = null)
{
    public static readonly RoutineProposal Unclear = new(RoutineProposalOutcome.Unclear);
}
