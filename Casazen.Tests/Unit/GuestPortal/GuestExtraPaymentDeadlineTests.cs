using Casazen.Core.GuestPortal;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public sealed class GuestExtraPaymentDeadlineTests
{
    private static readonly DateTime Approved = new(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void DueAt_ServiceFarAway_GivesFortyEightHours() =>
        Assert.Equal(Approved.AddHours(48), GuestExtraPaymentDeadline.DueAt(Approved, Approved.AddDays(10)));

    [Fact]
    public void DueAt_ServiceWithinTwoDays_EndsTwelveHoursBeforeIt() =>
        Assert.Equal(Approved.AddHours(18), GuestExtraPaymentDeadline.DueAt(Approved, Approved.AddHours(30)));

    [Fact]
    public void DueAt_ServiceVeryClose_KeepsAShortWindowBeforeTheService()
    {
        Assert.Equal(Approved.AddHours(2), GuestExtraPaymentDeadline.DueAt(Approved, Approved.AddHours(6)));
        Assert.Equal(Approved.AddMinutes(90), GuestExtraPaymentDeadline.DueAt(Approved, Approved.AddMinutes(90)));
    }

    [Fact]
    public void DueAt_ServiceAlreadyStarted_GivesTheMinimumWindow() =>
        Assert.Equal(Approved.AddHours(2), GuestExtraPaymentDeadline.DueAt(Approved, Approved.AddHours(-1)));

    [Theory]
    [InlineData(30, 0, null)]
    [InlineData(23, 0, 1)]
    [InlineData(23, 1, null)]
    [InlineData(1, 0, 2)]
    [InlineData(1, 1, 2)]
    [InlineData(1, 2, null)]
    public void ReminderToSend_FollowsTheThresholds(int hoursLeft, int alreadySent, int? expected)
    {
        var due = Approved.AddDays(3);
        Assert.Equal(expected, GuestExtraPaymentDeadline.ReminderToSend(due.AddHours(-hoursLeft), due, alreadySent));
    }

    [Fact]
    public void ReminderToSend_AfterTheDeadline_SendsNothing() =>
        Assert.Null(GuestExtraPaymentDeadline.ReminderToSend(Approved.AddHours(3), Approved.AddHours(2), 0));

    [Theory]
    [InlineData(48, 0)]
    [InlineData(18, 1)]
    [InlineData(2, 2)]
    public void RemindersCoveredByApproval_SkipsThresholdsAlreadyPassed(int hours, int expected) =>
        Assert.Equal(expected, GuestExtraPaymentDeadline.RemindersCoveredByApproval(Approved, Approved.AddHours(hours)));
}
