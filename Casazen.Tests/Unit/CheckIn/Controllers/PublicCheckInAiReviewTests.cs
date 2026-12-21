using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Controllers;
using Casazen.Web.DTOs.CheckIn;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Controllers;

public sealed class PublicCheckInAiReviewTests
{
    private const string Token = "token";
    private const string Surname = "ROSSI";
    private const string GivenNames = "MARIO";

    [Fact]
    public async Task ReadDocument_WithoutTheConsent_NeverSendsThePhotoToTheReview()
    {
        var rig = new Rig(flagOn: true);

        var response = await rig.ReadAsync(consent: false);

        rig.Reviewer.Verify(r => r.ReviewAsync(It.IsAny<Stream>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(response.Read);
        Assert.Null(response.AiFilled);
    }

    [Fact]
    public async Task ReadDocument_FlagOff_NeverSendsThePhotoEvenWithTheConsent()
    {
        var rig = new Rig(flagOn: false);

        var response = await rig.ReadAsync(consent: true);

        rig.Reviewer.Verify(r => r.ReviewAsync(It.IsAny<Stream>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(response.Read);
    }

    [Fact]
    public async Task ReadDocument_ConsentAndFlag_FillsWhatTheLocalReadingMissedAndSaysWhich()
    {
        var rig = new Rig(flagOn: true);
        rig.Reviewer.Setup(r => r.ReviewAsync(It.IsAny<Stream>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DocumentAiReview(
                new CheckInDocumentFields(GivenNames, Surname, null, null, null, null, null, null, null, null, null),
                [CheckInPrefillFields.FirstName, CheckInPrefillFields.LastName]));

        var response = await rig.ReadAsync(consent: true);

        Assert.True(response.Read);
        Assert.Equal(GivenNames, response.Guest!.FirstName);
        Assert.Equal(Surname, response.Guest.LastName);
        Assert.Equal([CheckInPrefillFields.FirstName, CheckInPrefillFields.LastName], response.AiFilled);
        rig.Reviewer.Verify(r => r.ReviewAsync(It.IsAny<Stream>(), It.Is<IReadOnlyList<string>>(m => m.Count == CheckInPrefillFields.Asked.Count), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReadDocument_TheReviewGivesNothing_TheAnswerIsTheLocalOne()
    {
        var rig = new Rig(flagOn: true);
        rig.Reviewer.Setup(r => r.ReviewAsync(It.IsAny<Stream>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DocumentAiReview.Nothing);

        var response = await rig.ReadAsync(consent: true);

        Assert.False(response.Read);
        Assert.Null(response.AiFilled);
    }

    [Fact]
    public async Task ReadDocument_TheReviewNamesSomebodyElse_IsRefusedAsAGuestMismatch()
    {
        var rig = new Rig(flagOn: true);
        rig.Reviewer.Setup(r => r.ReviewAsync(It.IsAny<Stream>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DocumentAiReview(
                new CheckInDocumentFields("LUIGI", "VERDI", null, null, null, null, null, null, null, null, null),
                [CheckInPrefillFields.FirstName, CheckInPrefillFields.LastName]));

        var response = await rig.ReadAsync(consent: true);

        Assert.False(response.Read);
        Assert.Equal("guest_mismatch", response.Reason);
        Assert.Null(response.Guest);
    }

    [Fact]
    public async Task MissingAiEntitlementKeepsTheLocalReadEvenWithConsent()
    {
        var rig = new Rig(flagOn: true, subscribed: false);
        var response = await rig.ReadAsync(consent: true);
        Assert.Null(response.AiFilled);
        rig.Reviewer.VerifyNoOtherCalls();
    }

    private sealed class Rig
    {
        private readonly PublicGuestCheckInController _controller;
        private readonly Mock<IStayGuestService> _roster = new();

        public Rig(bool flagOn, bool subscribed = true)
        {
            var booker = new Guest { Id = Guid.NewGuid(), FirstName = GivenNames, LastName = Surname };
            var booking = new Booking { Id = Guid.NewGuid(), GuestId = booker.Id, Guest = booker, NumberOfGuests = 1 };
            var session = new GuestCheckInSession { BookingId = booking.Id, Booking = booking };
            _roster.Setup(s => s.GetForBookingAsync(booking, It.IsAny<CancellationToken>())).ReturnsAsync([StayGuest.FromBooker(booking, booker)]);
            var checkIn = new Mock<IGuestCheckInService>();
            checkIn.Setup(s => s.GetSessionByTokenAsync(Token)).ReturnsAsync(session);
            var reader = new Mock<ICheckInDocumentReader>();
            reader.Setup(r => r.ReadAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(CheckInDocumentRead.Failed("not_document"));

            var flow = new Mock<IIdentityVerificationFlowService>();
            flow.Setup(f => f.CanUseAiAsync(session, It.IsAny<CancellationToken>())).ReturnsAsync(subscribed);
            _controller = new PublicGuestCheckInController(
                checkIn.Object,
                Mock.Of<IAlloggiatiCodeTableService>(),
                reader.Object,
                Mock.Of<IAlloggiatiReportScheduler>(),
                flow.Object,
                flagOn ? new TestFeatureFlags(FeatureFlags.CheckInAiDocumentReview) : new TestFeatureFlags(),
                Mock.Of<IStringLocalizer<SharedResources>>(),
                NullLogger<PublicGuestCheckInController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
        }

        public Mock<IDocumentAiReviewer> Reviewer { get; } = new();

        public async Task<CheckInDocumentReadResponse> ReadAsync(bool consent)
        {
            var picture = TestImages.Png(64, 40, seed: 7);
            var file = new FormFile(new MemoryStream(picture), 0, picture.Length, "file", "document.png")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/png",
            };
            var result = await _controller.ReadDocument(Token, file, _roster.Object, consent, Reviewer.Object);
            return Assert.IsType<CheckInDocumentReadResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        }
    }
}
