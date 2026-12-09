using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Xunit;

namespace Casazen.Tests.Unit.Regulatory;

public class SwissGuestRecordRulesTests
{
    private static readonly DateOnly Arrival = new(2026, 12, 10);

    [Fact]
    public void MissingFieldsOf_SwissGuestWithoutTheFieldsOfTheItalianRecord_LacksNothing()
    {
        var guest = SwissGuest();

        Assert.Empty(SwissGuestRecordRules.MissingFieldsOf(guest, swiss: true));
        Assert.True(SwissGuestRecordRules.IsDataComplete([guest], swiss: true));
    }

    [Fact]
    public void MissingFieldsOf_SameGuestInItaly_LacksSexPlaceOfBirthAndPlaceOfIssue()
    {
        var guest = SwissGuest();

        Assert.Equal(
            [AlloggiatiRecordRules.FieldGender, AlloggiatiRecordRules.FieldBornInItaly, AlloggiatiRecordRules.FieldDocumentIssuePlace],
            SwissGuestRecordRules.MissingFieldsOf(guest, swiss: false));
        Assert.False(SwissGuestRecordRules.IsDataComplete([guest], swiss: false));
    }

    [Fact]
    public void MissingFieldsOf_SwissGuestWithoutDocument_StillLacksItsTypeAndNumber()
    {
        var guest = SwissGuest();
        guest.DocumentType = null;
        guest.DocumentNumber = string.Empty;

        Assert.Equal(
            [AlloggiatiRecordRules.FieldDocumentType, AlloggiatiRecordRules.FieldDocumentNumber],
            SwissGuestRecordRules.MissingFieldsOf(guest, swiss: true));
        Assert.False(SwissGuestRecordRules.IsDataComplete([guest], swiss: true));
    }

    [Fact]
    public void Evaluate_SwissStay_NoMissingFieldOfTheItalianRecordAndTheItalianStayStillHasThem()
    {
        IReadOnlyList<StayGuest> guests = [SwissGuest()];

        var swiss = CheckInReadinessRules.Evaluate(new CheckInReadinessInput(guests, null, Arrival, 1, false, []) { InSwitzerland = true });
        var italy = CheckInReadinessRules.Evaluate(new CheckInReadinessInput(guests, null, Arrival, 1, false, []));

        Assert.DoesNotContain(swiss, issue => issue.Code == CheckInIssueCodes.GuestFieldMissing);
        Assert.Equal(
            [AlloggiatiRecordRules.FieldGender, AlloggiatiRecordRules.FieldBornInItaly, AlloggiatiRecordRules.FieldDocumentIssuePlace],
            italy.Where(issue => issue.Code == CheckInIssueCodes.GuestFieldMissing).Select(issue => issue.Field));
    }

    private static StayGuest SwissGuest() => new()
    {
        Position = 0,
        Type = StayGuestType.SingleGuest,
        FirstName = "Mario",
        LastName = "Rossi",
        DateOfBirth = new DateTime(1990, 5, 15, 0, 0, 0, DateTimeKind.Utc),
        CitizenshipName = "Italia",
        DocumentType = GuestDocumentType.IdentityCard,
        DocumentNumber = "CA1234567",
    };
}
