using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Xunit;

namespace Casazen.Tests.Unit.Bookings.Services;

public class BookingGuestSlotRulesTests
{
    private static readonly DateOnly Arrival = new(2026, 12, 20);

    private static string? Mask(string? number) => string.IsNullOrEmpty(number) ? null : "•••" + number[^3..];

    private static StayGuest Guest(int position, string firstName, string documentNumber = "") => new()
    {
        Position = position,
        Type = position == 1 ? StayGuestType.HeadOfFamily : StayGuestType.FamilyMember,
        FirstName = firstName,
        LastName = "Bianchi",
        DateOfBirth = new DateTime(2010, 6, 1, 0, 0, 0, DateTimeKind.Utc),
        DocumentNumber = documentNumber,
    };

    [Fact]
    public void Of_AStayWithNoGuestSaved_HasOneEmptySlotPerExpectedGuest()
    {
        var slots = BookingGuestSlotRules.Of(3, [], Arrival, swiss: false, identityAwaitsOperator: false, Mask);

        Assert.Equal(3, slots.Expected);
        Assert.Equal(0, slots.Saved);
        Assert.Equal(0, slots.Complete);
        Assert.Equal([1, 2, 3], slots.Slots.Select(s => s.Position));
        Assert.All(slots.Slots, s => Assert.Equal(GuestSlotStatus.Empty, s.Status));
    }

    [Fact]
    public void Of_AGuestWithMissingData_IsToComplete_AndItsDocumentNumberIsOnlyMasked()
    {
        var slots = BookingGuestSlotRules.Of(2, [Guest(1, "Giulia", "TESTAB1234")], Arrival, false, false, Mask);

        var first = slots.Slots[0];
        Assert.Equal(GuestSlotStatus.ToComplete, first.Status);
        Assert.NotEmpty(first.MissingFields);
        Assert.Equal("•••234", first.DocumentNumberMasked);
        Assert.DoesNotContain(slots.Slots, s => s.DocumentNumberMasked?.Contains("TESTAB1234", StringComparison.Ordinal) == true);
        Assert.Equal(GuestSlotStatus.Empty, slots.Slots[1].Status);
    }

    [Fact]
    public void Of_MoreGuestsSavedThanExpected_ShowsEveryGuestInOrder()
    {
        var slots = BookingGuestSlotRules.Of(1, [Guest(2, "Marco"), Guest(1, "Giulia")], Arrival, false, false, Mask);

        Assert.Equal(2, slots.Slots.Count);
        Assert.Equal(["Giulia", "Marco"], slots.Slots.Select(s => s.FirstName));
    }

    [Theory]
    [InlineData(2008, 12, 20, GuestSlotAge.Adult)]
    [InlineData(2008, 12, 21, GuestSlotAge.Minor)]
    public void AgeOn_CountsTheBirthdayOnTheArrivalDay(int year, int month, int day, GuestSlotAge expected)
    {
        Assert.Equal(expected, BookingGuestSlotRules.AgeOn(new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc), Arrival));
        Assert.Equal(GuestSlotAge.Unknown, BookingGuestSlotRules.AgeOn(null, Arrival));
    }
}
