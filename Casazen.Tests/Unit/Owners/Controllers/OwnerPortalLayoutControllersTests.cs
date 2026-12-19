using System.Reflection;
using System.Security.Claims;
using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Configuration;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Casazen.Web.Owners.Controllers;
using Casazen.Web.Owners.DTOs;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Owners.Controllers;

public class OwnerPortalLayoutControllersTests
{
    private static readonly Guid OwnerUserId = Guid.NewGuid();
    private static readonly OwnerPortalAccess Access = new(OwnerUserId, []);

    private readonly Mock<IOwnerPortalAccessResolver> _resolver = new();

    public OwnerPortalLayoutControllersTests() =>
        _resolver.Setup(r => r.ResolveAsync(OwnerUserId, It.IsAny<CancellationToken>())).ReturnsAsync(Access);

    [Fact]
    public void NewOwnerEndpoints_AreBehindAgencyTierOwnerBookingNetAndTheLayoutFlag()
    {
        Assert.Equal(
            [FeatureFlags.AgencyTier, FeatureFlags.OwnerBookingNet, FeatureFlags.OwnerPortalLayout],
            Gates(typeof(OwnerPortalSummaryController)).Order(StringComparer.Ordinal));
        var markRead = typeof(OwnerPortalCollaborationController).GetMethod(nameof(OwnerPortalCollaborationController.MarkDocumentRead))!;
        Assert.Equal(
            [FeatureFlags.AgencyTier, FeatureFlags.OwnerBookingNet, FeatureFlags.OwnerPortalLayout],
            Gates(typeof(OwnerPortalCollaborationController)).Concat(Gates(markRead)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Summary_WithoutAnOwnerClaim_Is401_AndReadsNothing()
    {
        var summary = new Mock<IOwnerPortalSummaryService>();
        var controller = WithUser(new OwnerPortalSummaryController(_resolver.Object, summary.Object, Options.Create(new Auth0Options())), owner: false);

        Assert.IsType<UnauthorizedResult>(await controller.Get(2026, 10, CancellationToken.None));
        summary.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Summary_AsksForTheAccessOfTheToken()
    {
        var expected = new OwnerPortalSummary(2026, 10, [], new OwnerPortalNights(0, 0, 0, 0m, 0, 0), []);
        var summary = new Mock<IOwnerPortalSummaryService>();
        summary.Setup(s => s.GetAsync(Access, 2026, 10, It.IsAny<CancellationToken>())).ReturnsAsync(expected);
        var controller = WithUser(new OwnerPortalSummaryController(_resolver.Object, summary.Object, Options.Create(new Auth0Options())));

        var ok = Assert.IsType<OkObjectResult>(await controller.Get(2026, 10, CancellationToken.None));

        Assert.Same(expected, ok.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bookings_OwnStaysAndWithholding_OnlyWithTheLayoutFlag(bool layout)
    {
        var bookings = new Mock<IOwnerPortalBookingService>();
        bookings.Setup(b => b.ListAsync(Access, null, null, OwnerPortalCountBy.Departure, null, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OwnerPortalBookingPage(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), OwnerPortalCountBy.Departure, []));
        bookings.Setup(b => b.GetNetAsync(Access, "ABC123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OwnerNetShare(Guid.NewGuid(), "TEST Proprietario", 100m, "EUR", OwnerNetStatus.Estimate, [], 631.20m));
        bookings.Setup(b => b.GetWithholdingAsync(Access, "ABC123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OwnerNetWithholding(true, 21m, true));
        var flags = layout ? new TestFeatureFlags(FeatureFlags.OwnerPortalLayout) : new TestFeatureFlags();
        var t = new Mock<IStringLocalizer<SharedResources>>();
        t.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
        var controller = WithUser(new OwnerPortalBookingsController(_resolver.Object, bookings.Object, t.Object, flags, Options.Create(new Auth0Options())));

        await controller.List(null, null, null, null, CancellationToken.None);
        var net = Assert.IsType<OwnerPortalBookingNetDto>(Assert.IsType<OkObjectResult>(await controller.Net("ABC123", CancellationToken.None)).Value);

        bookings.Verify(b => b.ListAsync(Access, null, null, OwnerPortalCountBy.Departure, null, layout, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(layout ? new OwnerNetWithholding(true, 21m, true) : null, net.Withholding);
        Assert.Equal(631.20m, net.Net);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Documents_ReaderStates_OnlyWithTheLayoutFlag(bool layout)
    {
        var documents = new OwnerPortalDocuments([], []);
        var collaboration = new Mock<IOwnerCollaborationService>();
        collaboration.Setup(c => c.ListDocumentsForOwnerAsync(Access, It.IsAny<CancellationToken>())).ReturnsAsync(documents);
        collaboration.Setup(c => c.WithReaderStatesAsync(Access, documents.Documents, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var flags = layout ? new TestFeatureFlags(FeatureFlags.OwnerBookingNet, FeatureFlags.OwnerPortalLayout) : new TestFeatureFlags(FeatureFlags.OwnerBookingNet);
        var controller = WithUser(new OwnerPortalCollaborationController(_resolver.Object, collaboration.Object, flags, Options.Create(new Auth0Options())));

        await controller.ListDocuments(CancellationToken.None);
        Assert.IsType<NoContentResult>(await controller.MarkDocumentRead(Guid.Empty, CancellationToken.None));

        collaboration.Verify(c => c.WithReaderStatesAsync(Access, documents.Documents, It.IsAny<CancellationToken>()), layout ? Times.Once() : Times.Never());
        collaboration.Verify(c => c.MarkDocumentReadAsync(Access, Guid.Empty, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static IEnumerable<string> Gates(MemberInfo member) => member.GetCustomAttributes<FeatureGateAttribute>(inherit: false).Select(g => g.Flag);

    private static T WithUser<T>(T controller, bool owner = true) where T : ControllerBase
    {
        var claims = owner ? new[] { new Claim(OwnerPortalClaims.OwnerId, OwnerUserId.ToString()) } : [];
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuthType")) },
        };
        return controller;
    }
}
