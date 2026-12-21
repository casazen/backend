using System.Security.Claims;
using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Web.Controllers;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Crm;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Controllers;

// The web app opens the no-access page only on a 403 with no business code: a caller with no scope must get Forbid(), never an empty page
// and never a list widened to the whole org.
public class GuestListsWithoutScopeTests
{
    private const string UserId = "auth0|guest-list-without-scope";
    private static readonly Guid OrgId = Guid.NewGuid();

    public static TheoryData<bool> WithAndWithoutOrg => new() { true, false };

    [Theory]
    [MemberData(nameof(WithAndWithoutOrg))]
    public async Task CrmGuestLists_CallerWithoutScope_AreForbidden_AndReadNothing(bool hasOrg)
    {
        var profiles = new Mock<ICrmProfileReadService>(MockBehavior.Strict);
        var controller = new CrmController(
            profiles.Object,
            Mock.Of<ICrmProfileMergeService>(MockBehavior.Strict),
            Org(hasOrg),
            NoScope(),
            new Casazen.Tests.Unit.Services.TestFeatureFlags(),
            NullLogger<CrmController>.Instance)
        {
            ControllerContext = Caller(),
        };

        var byGet = await controller.GetGuests(
            "mario@example.com", null, null, null, null, null, null, cancellationToken: CancellationToken.None);
        var byPost = await controller.SearchGuests(new CrmProfileSearchRequest { Search = "mario@example.com" }, CancellationToken.None);

        Assert.IsType<ForbidResult>(byGet.Result);
        Assert.IsType<ForbidResult>(byPost.Result);
        profiles.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(WithAndWithoutOrg))]
    public async Task GuestRegistryLists_CallerWithoutScope_AreForbidden_AndReadNothing(bool hasOrg)
    {
        var guests = new Mock<IGuestService>(MockBehavior.Strict);
        var controller = new GuestsController(
            guests.Object,
            Org(hasOrg),
            NoScope(),
            Mock.Of<IFileStorage>(MockBehavior.Strict),
            MayReadGuests(),
            NullLogger<GuestsController>.Instance)
        {
            ControllerContext = Caller(),
        };

        var byGet = await controller.GetAll("mario@example.com");
        var byPost = await controller.Search(new GuestSearchRequest { Search = "mario@example.com" });

        Assert.IsType<ForbidResult>(byGet.Result);
        Assert.IsType<ForbidResult>(byPost.Result);
        guests.VerifyNoOtherCalls();
    }

    private static IAuthorizationService MayReadGuests()
    {
        var authorization = new Mock<IAuthorizationService>();
        authorization
            .Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), It.IsAny<string>()))
            .ReturnsAsync(AuthorizationResult.Success());
        return authorization.Object;
    }

    private static IOrgContextResolver Org(bool hasOrg)
    {
        var orgs = new Mock<IOrgContextResolver>();
        orgs.Setup(o => o.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hasOrg ? OrgId : null);
        return orgs.Object;
    }

    private static IHostScopeResolver NoScope()
    {
        var scopes = new Mock<IHostScopeResolver>();
        scopes
            .Setup(s => s.ResolveAsync(UserId, It.IsAny<IReadOnlySet<string>>(), OrgId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((HostScope?)null);
        return scopes.Object;
    }

    private static ControllerContext Caller() => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", UserId)], "test")),
        },
    };
}
