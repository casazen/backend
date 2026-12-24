using System.ComponentModel.DataAnnotations;
using Casazen.Core.Routines.Models;

namespace Casazen.Web.Routines.DTOs;

public sealed record RoutineConversationDto([Required, MinLength(1), MaxLength(12)] IReadOnlyList<RoutineTurnDto> Turns)
{
    public IReadOnlyList<RoutineConversationTurn> ToTurns() => [.. Turns.Select(turn => new RoutineConversationTurn(turn.From == "host", turn.Text))];
}

public sealed record RoutineTurnDto([Required, RegularExpression("^(host|casazen)$")] string From, [Required, StringLength(500)] string Text);

public sealed record RecurringWorkDto(string ActivityType, int Count, string? Automation);

public sealed record ProposedActionDto(string Type, string? Text, int? DueInDays, int? Days, int? Hours, string? Tag, string? Body, string? Language,
    IReadOnlyList<string>? Kinds, int? MaxExtraNights, int? MaxPriceDrop)
{
    public static ProposedActionDto From(ProposedAction action) => new(
        action.Type.ToString(), action.Text, action.DueInDays, action.Days, action.Hours, action.Tag, action.Message?.Body, action.Message?.Language,
        action.StayChange?.Kinds.Select(kind => kind.ToString()).ToList(), action.StayChange?.MaxExtraNights, action.StayChange?.MaxPriceDrop);
}

public sealed record ProposedRoutineDto(
    string Name, string Summary, string EventType, int? Days, int? Hours, Guid? PropertyId, string? PropertyName, IReadOnlyList<string> Channels,
    int? MinNights, int? MaxNights, int? MinGuests, int? MaxGuests, IReadOnlyList<ProposedActionDto> Actions, string? NotCovered, int? CheckInLinkDays)
{
    public static ProposedRoutineDto From(ProposedRoutine routine) => new(
        routine.Name, routine.Summary, routine.Event.ToString(), routine.Days, routine.Hours, routine.Conditions.PropertyId, routine.Conditions.PropertyName,
        [.. (routine.Conditions.Channels ?? []).Select(channel => channel.ToString())],
        routine.Conditions.MinNights, routine.Conditions.MaxNights, routine.Conditions.MinGuests, routine.Conditions.MaxGuests,
        [.. routine.Actions.Select(ProposedActionDto.From)], routine.NotCovered, routine.CheckInLinkDays);
}

public sealed record RoutineProposalDto(
    string Outcome, string? Message, string? Reason, IReadOnlyList<string> Options, ProposedRoutineDto? Routine, IReadOnlyList<RecurringWorkDto> Recurring)
{
    public static RoutineProposalDto From(RoutineProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        return new RoutineProposalDto(
            proposal.Outcome.ToString(), proposal.Message, proposal.Reason?.ToString(), proposal.Options ?? [],
            proposal.Routine is { } routine ? ProposedRoutineDto.From(routine) : null,
            [.. (proposal.Recurring ?? []).Select(work => new RecurringWorkDto(work.ActivityType, work.Count, work.Automation?.ToString()))]);
    }
}
