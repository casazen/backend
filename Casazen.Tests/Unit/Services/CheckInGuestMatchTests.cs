using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CheckInGuestMatchTests
{
    private static readonly StayGuest Guest = new() { Position = 1, FirstName = "Luca", LastName = "D'Angelo" };
    private static CheckInDocumentFields Read(string first, string last) => new(first, last, null, null, null, null, null, null, null, null, null);

    [Theory]
    [InlineData("Lùca", "D ANGELO", false)]
    [InlineData("EUCA", "DANGELO", true)]
    [InlineData("UCA", "DANGELO", true)]
    [InlineData("LLuCA", "DANGELO", true)]
    public void UniqueName_SelectsBookedPosition(string first, string last, bool confirmation) =>
        Assert.Equal((1, confirmation), CheckInGuestMatch.Find([Guest], Read(first, last)));

    [Theory]
    [InlineData("ŁUCA", "LA MALFA", "Luca", "La Malfa", true)]
    [InlineData("LUCA", "LAMALFA", "Luca", "La Malfa", true)]
    [InlineData("MARIO", "ROSSI", "Luca", "La Malfa", false)]
    public void NearestBookedGuest_TheNameIsAtMostTwoLettersAway_IsTheBookedGuestAndNoOther(string first, string last, string bookedFirst, string bookedLast, bool expected)
    {
        var booked = new StayGuest { Position = 0, FirstName = bookedFirst, LastName = bookedLast };
        var found = CheckInGuestMatch.Nearest([booked], Read(first, last));
        Assert.Equal(expected, found is not null);
    }

    [Fact]
    public void NearestBookedGuest_TheReadingPutSurnameAndGivenNamesTheOtherWayRound_IsStillTheBookedGuest()
    {
        var booked = new StayGuest { Position = 0, FirstName = "Luca", LastName = "La Malfa" };
        Assert.Equal(booked, CheckInGuestMatch.Nearest([booked], Read("LA MALFA", "LUCA")));
    }

    [Fact]
    public void NearestBookedGuest_TwoEquallyNearGuests_AreNotChosen()
    {
        var a = new StayGuest { Position = 0, FirstName = "Lucb", LastName = "Rossi" };
        var b = new StayGuest { Position = 1, FirstName = "Luca", LastName = "Rossa" };
        Assert.Null(CheckInGuestMatch.Nearest([a, b], Read("Luca", "Rossi")));
    }

    [Fact]
    public void UnknownAndAmbiguousNamesAreNeverAssigned()
    {
        Assert.Null(CheckInGuestMatch.Find([Guest], Read("Luca", "Rossi")));
        Assert.Null(CheckInGuestMatch.Find([Guest, Guest], Read("Luca", "Dangelo")));
        Assert.Null(CheckInGuestMatch.Find([Guest], Read("UC", "Dangelo")));
        Assert.Null(CheckInGuestMatch.Find([Guest], Read("UCA", "DANGEL")));
        Assert.Null(CheckInGuestMatch.Find([Guest, Guest], Read("UCA", "Dangelo")));
    }

    [Fact]
    public void AcceptedDocumentNumber_BelongsToTheVerifiedGuest()
    {
        var session = new GuestCheckInSession { TokenHash = "test-session", BiometricOutcome = BiometricOutcome.Accept };
        var proof = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(session.TokenHash), "AB12345"u8));
        var check = new DocumentCheck(true, true, false, true, true, true, true, false);
        var stored = new StoredDocumentCheck(check, "front", DateTime.UnixEpoch,
            Back: new StoredDocumentPicture(null, true, check, proof), VerifyingGuestPosition: 1);
        session.DocumentCheckJson = JsonSerializer.Serialize(stored, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var matching = new StayGuestInput { DocumentNumber = "ab12345" };
        var different = new StayGuestInput { DocumentNumber = "CD67890" };
        Assert.Null(IdentityVerificationFlowService.VerifiedNumberMismatch(session, [different, matching]));
        Assert.Equal(1, IdentityVerificationFlowService.VerifiedNumberMismatch(session, [matching, different]));

        session.BiometricOutcome = null;
        Assert.Null(IdentityVerificationFlowService.VerifiedNumberMismatch(session, [matching, different]));
    }

    [Fact]
    public void AcceptedDocumentNumber_StillBelongsToTheVerifiedGuest_AfterTheSessionGetsANewToken()
    {
        var session = new GuestCheckInSession { TokenHash = "first-link", BiometricOutcome = BiometricOutcome.Accept };
        var proof = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("first-link"), "AB12345"u8));
        var check = new DocumentCheck(true, true, false, true, true, true, true, false);
        var stored = new StoredDocumentCheck(check, "front", DateTime.UnixEpoch,
            Back: new StoredDocumentPicture(null, true, check, proof), VerifyingGuestPosition: 1, ProofKey: "first-link");
        session.DocumentCheckJson = JsonSerializer.Serialize(stored, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        session.TokenHash = "link-renewed-at-the-door";

        var matching = new StayGuestInput { DocumentNumber = "ab12345" };
        var different = new StayGuestInput { DocumentNumber = "CD67890" };

        Assert.Null(IdentityVerificationFlowService.VerifiedNumberMismatch(session, [different, matching]));
        Assert.Equal(1, IdentityVerificationFlowService.VerifiedNumberMismatch(session, [matching, different]));
    }
}
