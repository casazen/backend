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

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WorkProof_RequiresAgencyRequest(bool owned, bool hasId)
    {
        var result = await HandleAsync(User("Host"), true, true, Grant, owned, hasId);
        Assert.Equal(owned && hasId, result.HasSucceeded);
        Assert.Equal(!owned || !hasId, result.HasFailed);
    }

    private static async Task<AuthorizationHandlerContext> HandleAsync(
        ClaimsPrincipal user, bool requested, bool delegable, SupplierDelegationGrant? grant, bool? owned = null, bool hasId = false)
    {
        var http = new DefaultHttpContext { User = user };
        var metadata = delegable ? new EndpointMetadataCollection(new SupplierDelegableAttribute { AgencyRequest = owned.HasValue }) : EndpointMetadataCollection.Empty;
        http.SetEndpoint(new Endpoint(null, metadata, "test"));
        var delegation = new Mock<ISupplierDelegationContext>();
        delegation.SetupGet(d => d.Requested).Returns(requested);
        delegation.Setup(d => d.AuthorizeAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(grant);
        var id = Guid.NewGuid();
        if (hasId) http.Request.RouteValues["id"] = id.ToString();
        var service = new Mock<ISupplierDelegationService>(MockBehavior.Strict);
        if (hasId)
            service.Setup(s => s.AgencyRequestIdsAsync(Grant,
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == id), It.IsAny<CancellationToken>()))
                .ReturnsAsync(owned == true ? new HashSet<Guid> { id } : new HashSet<Guid>());
        var handler = new SupplierAccessAuthorizationHandler(new HttpContextAccessor { HttpContext = http }, delegation.Object, service.Object);
        var context = new AuthorizationHandlerContext([new SupplierAccessRequirement()], user, http);

        await handler.HandleAsync(context);
        return context;
    }

    private static ClaimsPrincipal User(string role) =>
        new(new ClaimsIdentity([new Claim("sub", "auth0|user"), new Claim(ClaimTypes.Role, role)], "test"));
}
