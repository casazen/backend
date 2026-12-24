using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Services;
using Xunit;

namespace Casazen.Tests.Unit.Operations;

public class StayTaskRulesTests
{
    private static readonly DateTime Arrival = new(2026, 12, 20, 14, 0, 0, DateTimeKind.Utc);

    private static StayJourneyEntry Entry(DateOnly day, StayCheckInFact checkIn, StayIdentityFact identity, DateTime now, bool cancelled = false)
    {
        var arrivalAt = day.ToDateTime(new TimeOnly(14, 0), DateTimeKind.Utc);
        var facts = new StayJourneyFacts(Guid.NewGuid(), arrivalAt, arrivalAt.AddDays(2), false, 100m, 0m, false, "EUR", checkIn, 2, 0, true, identity,
            StayAlloggiatiFact.Scheduled, false, false, false, false, false, StayCleaningFact.None, null);
        var journey = StayJourneyRules.Compute(facts, StayJourneyPolicy.Default, now);
        var header = new StayBookingHeader(facts.BookingId, "AAAAA-BBBBB", "TEST Ospite", Guid.NewGuid(), "TEST Casa", "TST", "Europe/Rome", day, day.AddDays(2),
            arrivalAt, 2, 0, cancelled, null, null, null);
        return new StayJourneyEntry(header, journey);
    }

    [Fact]
    public void FromJourney_TakesOnlyTheStepsToDo()
    {
        var entry = Entry(new DateOnly(2026, 12, 30), StayCheckInFact.Completed, StayIdentityFact.AwaitingOperator, Arrival.AddDays(-5));

        var tasks = StayTaskRules.FromJourney(entry).ToList();

        Assert.Equal([StayTaskTypes.Payment, StayTaskTypes.Identity], tasks.Select(t => t.Type));
        Assert.All(tasks, t => Assert.Equal(StayActor.Host, t.Actor));
    }

    [Theory]
    [InlineData("alloggiati_to_send", true)]
    [InlineData("alloggiati_failed", true)]
    [InlineData("canton_to_send", false)]
    public void IsAlloggiatiSend_LeavesOutTheNoticeToASwissCanton(string code, bool expected)
    {
        var booking = Entry(new DateOnly(2026, 12, 30), StayCheckInFact.Completed, StayIdentityFact.Approved, Arrival).Booking;

        Assert.Equal(expected, StayTaskRules.IsAlloggiatiSend(
            new StayTask("x", StayTaskTypes.Alloggiati, booking, null, StayActor.Host, false, new StayStepText(code, []), null)));
    }

    [Fact]
    public void FromJourney_CancelledBooking_HasNoTasks()
    {
        var entry = Entry(new DateOnly(2026, 12, 30), StayCheckInFact.NotSent, StayIdentityFact.NotStarted, Arrival.AddDays(-5), cancelled: true);

        Assert.Empty(StayTaskRules.FromJourney(entry));
    }

    [Fact]
    public void Page_SortsBlockedFirst_FiltersByWho_AndCountsEverything()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var relaxed = Entry(new DateOnly(2026, 12, 30), StayCheckInFact.Sent, StayIdentityFact.NotStarted, now);
        var blocked = Entry(new DateOnly(2026, 12, 20), StayCheckInFact.Sent, StayIdentityFact.NotStarted, now);
        var sameDay = Entry(new DateOnly(2026, 12, 20), StayCheckInFact.Completed, StayIdentityFact.Approved, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        var tasks = new[] { relaxed, blocked, sameDay }.SelectMany(StayTaskRules.FromJourney).ToList();

        var all = StayTaskRules.Page(new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 31), tasks, StayTaskWho.All, null);
        var guest = StayTaskRules.Page(new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 31), tasks, StayTaskWho.Guest, null);
        var payments = StayTaskRules.Page(new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 31), tasks, StayTaskWho.All, new HashSet<string> { StayTaskTypes.Payment });

        Assert.Equal([new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 30)], all.Days.Select(d => d.Day));
        Assert.True(all.Days[0].Tasks[0].ArrivalBlocked);
        Assert.Equal(tasks.Count, all.Counts.All);
        Assert.Equal(all.Counts with { ByType = guest.Counts.ByType }, guest.Counts);
        Assert.Equal(all.Counts.ByType, guest.Counts.ByType);
        Assert.All(guest.Days.SelectMany(d => d.Tasks), t => Assert.Equal(StayActor.Guest, t.Actor));
        Assert.All(payments.Days.SelectMany(d => d.Tasks), t => Assert.Equal(StayTaskTypes.Payment, t.Type));
        Assert.Equal(3, all.Counts.ByType[StayTaskTypes.Payment]);
    }
}
