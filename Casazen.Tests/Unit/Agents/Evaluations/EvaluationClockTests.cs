using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public sealed class EvaluationClockTests
{
    [Fact]
    public void Case_AfterOneThatWaitedForDays_BeginsOnTheSameDay()
    {
        var clock = new EvaluationClock();
        var first = clock.BeginDay();
        clock.MoveTo(clock.Now.AddDays(9));

        var second = clock.BeginDay();

        // Midnight in Rome can pass between the two.
        Assert.InRange(second.DayNumber - first.DayNumber, 0, 1);
        Assert.Equal(second, RomeCalendar.DateInRome(clock.Now));
        Assert.Equal(10, TimeZoneInfo.ConvertTimeFromUtc(clock.Now, RomeCalendar.TimeZone).Hour);
    }

    [Fact]
    public void Case_NeverGoesBack_WhileItIsPlayed()
    {
        var clock = new EvaluationClock();
        clock.BeginDay();
        var later = clock.Now.AddDays(2);
        clock.MoveTo(later);

        clock.MoveTo(later.AddDays(-1));

        Assert.True(clock.Now >= later);
    }

    [Fact]
    public void Case_PlayedBesideAClockFurtherOn_BeginsAfterIt()
    {
        var clock = new EvaluationClock();
        var other = clock.Now.AddDays(40);
        clock.NotBefore = other;

        var day = clock.BeginDay();

        Assert.True(day > RomeCalendar.DateInRome(other));
        Assert.True(clock.Now > other);
    }
}
