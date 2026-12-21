using System.Security.Claims;
using Casazen.Core.Authorization;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Controllers;

// The web app reads a 401 as an expired session and asks to sign in again: a member whose reach on the org cannot be resolved must get a 403.
public class CampaignsControllerScopeTests : IAsyncLifetime
{
    private readonly AppDbContext _db = HostScopeScenario.NewInMemoryDb();
    private readonly Mock<ICampaignService> _campaigns = new(MockBehavior.Strict);
    private readonly Mock<IHostScopeResolver> _scopes = new();
    private readonly Mock<IOrgContextResolver> _orgs = new();
    private HostScopeWorld _world = null!;

    public async Task InitializeAsync()
    {
        _world = await HostScopeScenario.SeedAsync(_db);
        _orgs.Setup(o => o.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_world.OrgId);
        _scopes.Setup(s => s.ResolveAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HostScope?)null);
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private CampaignsController Controller() => new(_campaigns.Object, _db, _orgs.Object, _scopes.Object)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "auth0|disattivato")], "test")) },
        },
    };

    private static Condition AnyCondition() => new()
    {
        Groups = [new ConditionGroup { Operator = "AND", Rules = [new ConditionRule { FieldId = "stage", Operator = "in", Value = new[] { "loyal" } }] }],
    };

    private static CreateSegmentRequest SegmentRequest() => new() { Name = "Fedeli", Condition = AnyCondition() };

    public static TheoryData<string> SegmentEndpoints() =>
        new() { "PreviewSegment", "PreviewCondition", "GetSegments", "CreateSegment", "UpdateSegment", "DeleteSegment" };

    private Task<IActionResult> CallAsync(CampaignsController controller, string endpoint) => endpoint switch
    {
        "PreviewSegment" => Result(controller.PreviewSegment(Guid.NewGuid())),
        "PreviewCondition" => Result(controller.PreviewCondition(new SegmentPreviewRequest { Condition = AnyCondition() })),
        "GetSegments" => Result(controller.GetSegments()),
        "CreateSegment" => Result(controller.CreateSegment(SegmentRequest())),
        "UpdateSegment" => Result(controller.UpdateSegment(Guid.NewGuid(), SegmentRequest())),
        "DeleteSegment" => controller.DeleteSegment(Guid.NewGuid()),
        _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
    };

    private static async Task<IActionResult> Result<T>(Task<ActionResult<T>> call) => (await call).Result!;

    [Theory]
    [MemberData(nameof(SegmentEndpoints))]
    public async Task SegmentEndpoint_WithAnIdentityThatHasNoReach_IsForbidden_AndTouchesNothing(string endpoint)
    {
        var result = await CallAsync(Controller(), endpoint);

        Assert.IsType<ForbidResult>(result);
        _campaigns.VerifyNoOtherCalls();
        Assert.Empty(_db.GuestSegments);
        _scopes.Verify(s => s.ResolveAsync("auth0|disattivato", It.IsAny<IReadOnlySet<string>>(), _world.OrgId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [MemberData(nameof(SegmentEndpoints))]
    public async Task SegmentEndpoint_WithoutAnOrganization_IsUnauthorized(string endpoint)
    {
        _orgs.Setup(o => o.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)null);

        var result = await CallAsync(Controller(), endpoint);

        Assert.IsType<UnauthorizedResult>(result);
        _campaigns.VerifyNoOtherCalls();
        _scopes.VerifyNoOtherCalls();
    }
}
