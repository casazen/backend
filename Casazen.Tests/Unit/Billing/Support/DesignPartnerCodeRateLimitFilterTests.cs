using System.Security.Claims;
using Casazen.Core.Services;
using Casazen.Web.Billing.DTOs;
using Casazen.Web.DTOs.Billing;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Billing.Support;

public class DesignPartnerCodeRateLimitFilterTests
{
    private static DesignPartnerCodeRateLimitFilter Filter() => new(
        new DesignPartnerCodeRateLimiter(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:DesignPartnerCode:PermitLimit"] = "2",
        }).Build()),
        NullLogger<DesignPartnerCodeRateLimitFilter>.Instance);

    private static CreateCheckoutSessionRequest Checkout(string? code) => new()
    {
        PlanTier = "Agency",
        CommercialSignup = new CommercialSignup { Catalog = CommercialCatalogs.Base31, PartnerCode = code },
    };

    [Fact]
    public async Task CheckAndCheckout_ShareOneCounterPerPerson()
    {
        var filter = Filter();

        Assert.True(await RanAsync(filter, "auth0|a", new DesignPartnerCheckRequest { Code = "TEST-ONE" }));
        Assert.True(await RanAsync(filter, "auth0|a", Checkout("TEST-TWO")));
        Assert.False(await RanAsync(filter, "auth0|a", Checkout("TEST-THREE")));
        Assert.False(await RanAsync(filter, "auth0|a", new DesignPartnerCheckRequest { Code = "TEST-FOUR" }));
        Assert.True(await RanAsync(filter, "auth0|b", new DesignPartnerCheckRequest { Code = "TEST-FOUR" }));
    }

    [Fact]
    public async Task CheckoutWithoutCode_IsNotCounted()
    {
        var filter = Filter();

        for (var attempt = 0; attempt < 5; attempt++)
            Assert.True(await RanAsync(filter, "auth0|a", Checkout(null)));
        Assert.True(await RanAsync(filter, "auth0|a", new DesignPartnerCheckRequest { Code = "TEST-ONE" }));
    }

    private static async Task<bool> RanAsync(IAsyncActionFilter filter, string user, object body)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user)], "test")),
        };
        var context = new ActionExecutingContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()), [],
            new Dictionary<string, object?> { ["request"] = body }, controller: new object());
        var ran = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(context, [], controller: new object()));
        });
        if (!ran) Assert.Equal(StatusCodes.Status429TooManyRequests, Assert.IsType<ObjectResult>(context.Result).StatusCode);
        return ran;
    }
}
