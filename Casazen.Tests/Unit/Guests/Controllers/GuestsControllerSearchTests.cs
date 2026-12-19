using System.Security.Claims;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Guests.Contracts;
using Casazen.Core.Services;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Controllers;
using Casazen.Web.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Guests.Controllers;

public class GuestsControllerSearchTests
{
    private const string UserId = "auth0|guest-list-search";
    private static readonly Guid OrgId = Guid.NewGuid();

    [Fact]
    public async Task Search_FlagOffWithoutGuestRead_IsForbidden_AndReadsNothing()
    {
        var guests = new Mock<IGuestService>(MockBehavior.Strict);

        var result = await Controller(guests, mayReadGuests: false, insights: false).Search(new GuestSearchRequest());

        Assert.IsType<ForbidResult>(result.Result);
        guests.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Search_FlagOffWithGuestRead_ServesTheOldListWithoutCounts()
    {
        var guests = new Mock<IGuestService>(MockBehavior.Strict);
        guests.Setup(g => g.GetGuestsPageAsync(It.IsAny<HostScope>(), "rossi", 1, 20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(([Guest()], 1));

        var result = await Controller(guests, mayReadGuests: true, insights: false)
            .Search(new GuestSearchRequest { Search = "rossi", Status = GuestListStatus.InHouse });

        var page = Assert.IsType<PagedResultDto<GuestSummaryDto>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.IsNotType<GuestListPageDto>(page);
        Assert.Null(Assert.Single(page.Items).StaysCount);
    }

    [Fact]
    public async Task Search_FlagOnWithGuestRead_PassesTheFiltersAndReturnsContactsAndCounts()
    {
        var guests = new Mock<IGuestService>(MockBehavior.Strict);
        GuestListQuery? asked = null;
        guests.Setup(g => g.GetGuestListAsync(It.IsAny<HostScope>(), It.IsAny<GuestListQuery>(), It.IsAny<CancellationToken>()))
            .Callback<HostScope, GuestListQuery, CancellationToken>((_, q, _) => asked = q)
            .ReturnsAsync(Page());
        var propertyId = Guid.NewGuid();

        var result = await Controller(guests, mayReadGuests: true, insights: true).Search(new GuestSearchRequest
        {
            Search = "mario@example.com",
            Status = GuestListStatus.Returning,
            Country = "IT",
            Language = "it",
            PropertyId = propertyId,
            Sort = GuestListSort.NextArrival,
            Page = 0,
            PageSize = 500,
        });

        var page = Assert.IsType<GuestListPageDto>(result.Value);
        Assert.Equal(new GuestListQuery("mario@example.com", GuestListStatus.Returning, "IT", "it", propertyId, GuestListSort.NextArrival, 1, 100, true), asked);
        Assert.False(page.PersonalDataHidden);
        Assert.Equal(new GuestListCountsDto(3, 1, 1, 2, 1), page.Counts);
        var item = Assert.Single(page.Items);
        Assert.Equal("mario@example.com", item.Email);
        Assert.Equal(GuestMarketingConsentState.Granted, item.MarketingConsent);
        Assert.Equal(2, item.StaysCount);
    }

    [Fact]
    public async Task Search_FlagOnWithoutGuestRead_HidesContactsAndConsent_AndSearchesNamesOnly()
    {
        var guests = new Mock<IGuestService>(MockBehavior.Strict);
        GuestListQuery? asked = null;
        guests.Setup(g => g.GetGuestListAsync(It.IsAny<HostScope>(), It.IsAny<GuestListQuery>(), It.IsAny<CancellationToken>()))
            .Callback<HostScope, GuestListQuery, CancellationToken>((_, q, _) => asked = q)
            .ReturnsAsync(Page());

        var result = await Controller(guests, mayReadGuests: false, insights: true).Search(new GuestSearchRequest { Search = "Rossi" });

        var page = Assert.IsType<GuestListPageDto>(result.Value);
        Assert.False(asked!.SearchContacts);
        Assert.Equal(GuestListStatus.All, asked.Status);
        Assert.Equal(GuestListSort.Recent, asked.Sort);
        Assert.True(page.PersonalDataHidden);
        var item = Assert.Single(page.Items);
        Assert.Null(item.Email);
        Assert.Null(item.PhoneNumber);
        Assert.Null(item.MarketingConsent);
        Assert.Null(item.MarketingConsentChannels);
        Assert.Equal("Rossi", item.LastName);
        Assert.Equal(2, item.StaysCount);
        Assert.Null(page.Counts!.MarketingConsent);
        Assert.Equal(2, page.Counts.Returning);
    }

    [Fact]
    public async Task Search_FlagOnWithoutGuestRead_MarketingConsentFilter_IsForbidden()
    {
        var guests = new Mock<IGuestService>(MockBehavior.Strict);

        var result = await Controller(guests, mayReadGuests: false, insights: true)
            .Search(new GuestSearchRequest { Status = GuestListStatus.MarketingConsent });

        Assert.IsType<ForbidResult>(result.Result);
        guests.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Search_FlagOnWithoutScope_IsForbidden()
    {
        var guests = new Mock<IGuestService>(MockBehavior.Strict);

        var result = await Controller(guests, mayReadGuests: false, insights: true, hasScope: false).Search(new GuestSearchRequest());

        Assert.IsType<ForbidResult>(result.Result);
        guests.VerifyNoOtherCalls();
    }

    private static Guest Guest() => new()
    {
        OrgId = OrgId,
        FirstName = "Mario",
        LastName = "Rossi",
        Email = "mario@example.com",
        PhoneNumber = "+390000000000",
    };

    private static GuestListPage Page() => new(
        [
            new GuestListRow(
                Guest(), "it", 2, false,
                new GuestStayReference(Guid.NewGuid(), Guid.NewGuid(), "Casa TEST", "CT", DateTime.UtcNow.AddDays(3), DateTime.UtcNow.AddDays(5)),
                null, 400m, "EUR", GuestMarketingConsentState.Granted, ["email"]),
        ],
        3,
        new GuestListCounts(3, 1, 1, 2, 1));

    private static GuestsController Controller(Mock<IGuestService> guests, bool mayReadGuests, bool insights, bool hasScope = true)
    {
        var orgs = new Mock<IOrgContextResolver>();
        orgs.Setup(o => o.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(OrgId);
        var scopes = new Mock<IHostScopeResolver>();
        scopes.Setup(s => s.ResolveAsync(UserId, It.IsAny<IReadOnlySet<string>>(), OrgId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasScope ? new HostScope(OrgId) : null);
        var authorization = new Mock<IAuthorizationService>();
        authorization.Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), CasazenPolicies.GuestRead))
            .ReturnsAsync(mayReadGuests ? AuthorizationResult.Success() : AuthorizationResult.Failed());

        return new GuestsController(
            guests.Object,
            orgs.Object,
            scopes.Object,
            Mock.Of<IFileStorage>(MockBehavior.Strict),
            authorization.Object,
            NullLogger<GuestsController>.Instance,
            insights ? new TestFeatureFlags(FeatureFlags.GuestListInsights) : new TestFeatureFlags())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", UserId)], "test")),
                },
            },
        };
    }
}
