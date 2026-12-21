using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Casazen.Tests.Unit.Controllers;

public class GuestsControllerAuthorizationTests
{
    [Theory]
    [InlineData(nameof(GuestsController.GetAll))]
    [InlineData(nameof(GuestsController.GetById))]
    [InlineData(nameof(GuestsController.GetDocumentNumber))]
    [InlineData(nameof(GuestsController.DownloadDocumentScan))]
    [InlineData(nameof(GuestsController.Create))]
    [InlineData(nameof(GuestsController.Update))]
    [InlineData(nameof(GuestsController.Delete))]
    public void GuestsController_EveryActionButTheSearch_RequiresGuestRead(string actionName)
    {
        Assert.Contains("RequireContext:short-rent:guest.read", PoliciesOf(actionName));
        Assert.DoesNotContain("PropertyOwner", PoliciesOf(actionName));
    }

    [Fact]
    public void GuestsController_Search_RequiresBookingReadAndChecksGuestReadInside()
    {
        var policies = PoliciesOf(nameof(GuestsController.Search));

        Assert.Contains("RequireContext:short-rent:booking.read", policies);
        Assert.DoesNotContain("RequireContext:short-rent:guest.read", policies);
    }

    [Fact]
    public void GuestsController_Class_RequiresAnAuthenticatedCaller()
    {
        Assert.NotEmpty(typeof(GuestsController).GetCustomAttributes(typeof(AuthorizeAttribute), false));
    }

    private static string?[] PoliciesOf(string actionName) =>
        typeof(GuestsController).GetCustomAttributes(typeof(AuthorizeAttribute), false)
            .Concat(typeof(GuestsController).GetMethods().Single(m => m.Name == actionName).GetCustomAttributes(typeof(AuthorizeAttribute), false))
            .Cast<AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ToArray();

    [Theory]
    [InlineData(nameof(GuestsController.Create), "RequireContext:short-rent:guest.write")]
    [InlineData(nameof(GuestsController.Update), "RequireContext:short-rent:guest.write")]
    [InlineData(nameof(GuestsController.Delete), "RequireContext:short-rent:guest.manage")]
    public void GuestsController_WriteEndpointsRequireTheirContextPermission(string actionName, string expectedPolicy)
    {
        var methodPolicies = typeof(GuestsController)
            .GetMethods()
            .Single(m => m.Name == actionName)
            .GetCustomAttributes(typeof(AuthorizeAttribute), false)
            .Cast<AuthorizeAttribute>()
            .Select(a => a.Policy)
            .ToArray();

        Assert.Contains(expectedPolicy, methodPolicies);
        if (actionName == nameof(GuestsController.Delete))
            Assert.DoesNotContain("RequireContext:short-rent:guest.write", methodPolicies);
    }
}
