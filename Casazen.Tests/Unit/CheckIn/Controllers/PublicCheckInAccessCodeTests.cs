using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Services;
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

public class PublicCheckInAccessCodeTests
{
    private const string CheckInToken = "checkin-token";
    private const string PortalToken = "stay_abcdefghijklmnopqrstuvwxyz012345";
    private const string LockCode = "4821#";

    private readonly Mock<IGuestCheckInService> _checkIn = new();
    private readonly Mock<IAccessCodeService> _codes = new();
    private readonly GuestCheckInSession _session = new() { Id = Guid.NewGuid(), BookingId = Guid.NewGuid(), OrgId = Guid.NewGuid() };

    [Fact]
    public async Task RevealAccessCode_CompletedCheckInWithAVerifiedCode_ReleasesItOnTheScreenChannelAndIsNotCached()
    {
        Completed(CheckInToken);
        _codes.Setup(c => c.ReleaseToGuestAsync(_session.BookingId, AccessCodeReleaseChannels.CheckInScreen, It.IsAny<CancellationToken>())).ReturnsAsync(LockCode);
        var controller = Controller();

        var answer = Answer(await controller.RevealAccessCode(CheckInToken));

        Assert.Equal(LockCode, answer.Code);
        Assert.Null(answer.Held);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        _codes.Verify(c => c.GetArrivalCodeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _codes.Verify(c => c.RecordReleaseAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RevealAccessCode_LinkUnknownExpiredOrNotCompleted_Answers404AndReleasesNothing()
    {
        var result = await Controller().RevealAccessCode(CheckInToken);

        Assert.IsType<NotFoundResult>(result.Result);
        _codes.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RevealAccessCode_WithoutTheAccessCodeService_Answers404()
    {
        Completed(CheckInToken);

        var result = await Controller(withCodes: false).RevealAccessCode(CheckInToken);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task RevealAccessCode_CheckInLinkWithoutAVerifiedCode_NeverReadsTheArrivalCode_AndSaysWhyItIsHeld()
    {
        Completed(CheckInToken);
        _codes.Setup(c => c.GetArrivalCodeAsync(_session.OrgId, _session.BookingId, It.IsAny<CancellationToken>())).ReturnsAsync(LockCode);
        _codes.Setup(c => c.GetHoldReasonAsync(_session.BookingId, It.IsAny<CancellationToken>())).ReturnsAsync(AccessCodeHoldReasons.TouristTaxDue);

        var answer = Answer(await Controller().RevealAccessCode(CheckInToken));

        Assert.Null(answer.Code);
        Assert.Equal(AccessCodeHoldReasons.TouristTaxDue, answer.Held);
        _codes.Verify(c => c.GetArrivalCodeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _codes.Verify(c => c.RecordReleaseAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RevealAccessCode_PortalLinkOnceTheArrivalAccessStarts_ReleasesTheArrivalCodeOnThePortalChannel()
    {
        Completed(PortalToken);
        _codes.Setup(c => c.GetArrivalCodeAsync(_session.OrgId, _session.BookingId, It.IsAny<CancellationToken>())).ReturnsAsync(LockCode);

        var answer = Answer(await Controller().RevealAccessCode(PortalToken));

        Assert.Equal(LockCode, answer.Code);
        Assert.Null(answer.Held);
        _codes.Verify(c => c.RecordReleaseAsync(_session.BookingId, AccessCodeReleaseChannels.ArrivalPortal, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RevealAccessCode_PortalLinkBeforeAnyCodeIsReleasable_AnswersNoCodeAndRecordsNothing()
    {
        Completed(PortalToken);

        var answer = Answer(await Controller().RevealAccessCode(PortalToken));

        Assert.Null(answer.Code);
        Assert.Null(answer.Held);
        _codes.Verify(c => c.RecordReleaseAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void Completed(string token) => _checkIn.Setup(s => s.GetCompletedSessionByTokenAsync(token)).ReturnsAsync(_session);

    private static CheckInAccessCodeResponse Answer(ActionResult<CheckInAccessCodeResponse> result) =>
        Assert.IsType<CheckInAccessCodeResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private PublicGuestCheckInController Controller(bool withCodes = true) => new(
        _checkIn.Object,
        Mock.Of<IAlloggiatiCodeTableService>(),
        Mock.Of<ICheckInDocumentReader>(),
        Mock.Of<IAlloggiatiReportScheduler>(),
        Mock.Of<IIdentityVerificationFlowService>(),
        Mock.Of<IFeatureFlags>(),
        Mock.Of<IStringLocalizer<SharedResources>>(),
        NullLogger<PublicGuestCheckInController>.Instance,
        accessCodes: withCodes ? _codes.Object : null)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };
}
