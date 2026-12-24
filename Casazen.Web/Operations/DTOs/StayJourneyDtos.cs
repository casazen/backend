using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Services;
using Casazen.Web.Operations.Mapping;

namespace Casazen.Web.Operations.DTOs;

public sealed record StayStepDto(string Key, string Label, StayStepState State, StayActor? Actor, DateTime? DueAt, string Text, string? Task, string? ShortText = null)
{
    public static StayStepDto From(StayStep step, bool inSwitzerland, StayJourneyTexts texts) =>
        new(step.Key, texts.Label(step.Key, inSwitzerland), step.State, step.Actor, step.DueAt, texts.Text(step.Text), step.Task, texts.Short(step.Text));
}

public sealed record StayNextActionDto(string Step, StayActor Actor, DateTime? DueAt, string Text);

public sealed record StayJourneyDto(
    Guid BookingId,
    bool ArrivalBlocked,
    string? BlockedReason,
    int BlockedThresholdHours,
    StayNextActionDto? NextAction,
    int PendingDecisions,
    IReadOnlyList<StayStepDto> Steps)
{
    public static StayJourneyDto From(StayJourney journey, bool inSwitzerland, StayJourneyTexts texts) => new(
        journey.BookingId,
        journey.ArrivalBlocked,
        journey.BlockedReason,
        journey.BlockedThresholdHours,
        journey.NextAction is { } next ? new StayNextActionDto(next.Step, next.Actor, next.DueAt, texts.Text(next.Text)) : null,
        journey.PendingDecisions,
        journey.Steps.Select(s => StayStepDto.From(s, inSwitzerland, texts)).ToList());
}

public sealed record StayJourneySettingsRequest(int BlockedThresholdHours, IReadOnlyList<string>? DisabledSteps, StayJourneyGuestReminders? GuestReminders);
