using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Routines.Services;
using Xunit;

namespace Casazen.Tests.Unit.Routines.Services;

public class RoutineDraftPromptTests
{
    [Fact]
    public void Parse_FencedAnswer_ReadsEveryStep()
    {
        var draft = RoutineDraftPrompt.Parse("```json\n{\"event\":\"AfterCheckin\",\"days\":3,\"action\":\"MessageToGuest\",\"minNights\":7,\"minGuests\":null,\"directOnly\":true}\n```");

        Assert.Equal(new RoutineDraft(RoutineEventType.AfterCheckin, 3, RoutineActionType.MessageToGuest, 7, null, true), draft);
    }

    [Theory]
    [InlineData("""{"event":"BookingConfirmed","days":3,"action":"Wait","minNights":0,"minGuests":9999}""")]
    [InlineData("""{"event":"BookingConfirmed","days":"3","action":17,"minNights":"7","minGuests":2.5,"directOnly":"true"}""")]
    public void Parse_StepsOutsideTheOnesOffered_AreDropped(string answer) =>
        Assert.Equal(RoutineDraft.Empty with { Event = RoutineEventType.BookingConfirmed }, RoutineDraftPrompt.Parse(answer));

    [Fact]
    public void Parse_WaitAfterAnEventWithoutDays_IsKeptApartFromTheDaysOfTheEvent()
    {
        var draft = RoutineDraftPrompt.Parse("{\"event\":\"BookingConfirmed\",\"waitDays\":2,\"action\":\"SendAccessCode\"}");

        Assert.Equal(RoutineEventType.BookingConfirmed, draft.Event);
        Assert.Equal(RoutineActionType.SendAccessCode, draft.Action);
        Assert.Equal(2, draft.WaitDays);
        Assert.Null(draft.Days);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Non ho capito")]
    [InlineData("[1]")]
    [InlineData("""{"event":"WeeklyRecurrence","action":"none"}""")]
    public void Parse_UnusableAnswer_IsEmpty(string? answer) => Assert.Equal(RoutineDraft.Empty, RoutineDraftPrompt.Parse(answer));
}
