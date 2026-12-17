using System.Security.Claims;
using Casazen.Core.Suppliers;
using Casazen.Core.Suppliers.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Suppliers.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Authorization;

public class SupplierAccessAuthorizationHandlerTests
{
    private static readonly SupplierDelegationGrant Grant = new(Guid.NewGuid(), Guid.NewGuid(), "auth0|admin");

    [Fact]
    public async Task NoHeader_SupplierRole_Succeeds()
    {
        var context = await HandleAsync(User(SupplierAccessAuthorizationHandler.SupplierRole), requested: false, delegable: false, grant: null);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task NoHeader_WithoutSupplierRole_DoesNotSucceed()
    {
        var context = await HandleAsync(User("Host"), requested: false, delegable: true, grant: Grant);

        Assert.False(context.HasSucceeded);
    }

    [Fact]
    public async Task Header_DelegableRouteWithGrant_Succeeds()
    {
        var context = await HandleAsync(User("Host"), requested: true, delegable: true, grant: Grant);

        Assert.True(context.HasSucceeded);
    }

    [Fact]
    public async Task Header_RouteNotDelegable_FailsEvenForASupplier()
    {
        var context = await HandleAsync(User(SupplierAccessAuthorizationHandler.SupplierRole), requested: true, delegable: false, grant: Grant);

        Assert.True(context.HasFailed);
        Assert.Contains(context.FailureReasons, reason => reason.Message == SupplierDelegation.DeniedCode);
    }

    [Fact]
    public async Task Header_DelegableRouteWithoutGrant_Fails()
    {
        var context = await HandleAsync(User("Host"), requested: true, delegable: true, grant: null);

        Assert.True(context.HasFailed);
    }

    private static async Task<AuthorizationHandlerContext> HandleAsync(
        ClaimsPrincipal user, bool requested, bool delegable, SupplierDelegationGrant? grant)
    {
        var http = new DefaultHttpContext { User = user };
        var metadata = delegable ? new EndpointMetadataCollection(new SupplierDelegableAttribute()) : EndpointMetadataCollection.Empty;
        http.SetEndpoint(new Endpoint(null, metadata, "test"));
        var delegation = new Mock<ISupplierDelegationContext>();
        delegation.SetupGet(d => d.Requested).Returns(requested);
        delegation.Setup(d => d.AuthorizeAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(grant);
        var handler = new SupplierAccessAuthorizationHandler(new HttpContextAccessor { HttpContext = http }, delegation.Object);
        var context = new AuthorizationHandlerContext([new SupplierAccessRequirement()], user, http);

        await handler.HandleAsync(context);
        return context;
    }

    private static ClaimsPrincipal User(string role) =>
        new(new ClaimsIdentity([new Claim("sub", "auth0|user"), new Claim(ClaimTypes.Role, role)], "test"));
}
